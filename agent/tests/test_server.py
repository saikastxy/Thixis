"""Exercise the published stdio entry point with independent MCP client sessions."""
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


SERVER = Path(__file__).resolve().parents[1] / "server.py"


def request(request_id, method, params=None):
    message = {"jsonrpc": "2.0", "id": request_id, "method": method}
    if params is not None:
        message["params"] = params
    return message


def handshake(version="2025-06-18"):
    return [request(1, "initialize", {"protocolVersion": version, "capabilities": {},
                                     "clientInfo": {"name": "test-client", "version": "1"}}),
            {"jsonrpc": "2.0", "method": "notifications/initialized"}]


def call(request_id, name, **arguments):
    return request(request_id, "tools/call", {"name": name, "arguments": arguments})


def tool_value(reply):
    return json.loads(reply["result"]["content"][0]["text"])


class ServerTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)

    def exchange(self, messages, options=None):
        payload = b"".join((item if isinstance(item, bytes) else json.dumps(item).encode()) + b"\n"
                           for item in messages)
        options = options or ["--workspace", str(self.root)]
        proc = subprocess.run([sys.executable, "-I", "-B", str(SERVER), *options],
                              input=payload, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=20)
        self.assertEqual(proc.returncode, 0, proc.stderr.decode(errors="replace"))
        return [json.loads(line) for line in proc.stdout.decode("utf-8").splitlines()]

    def test_select_projects_context_read_only_and_handoff(self):
        writable = self.root / "app"
        readonly = self.root / "reference"
        writable.mkdir()
        readonly.mkdir()
        (writable / "README.md").write_text("项目说明" * 4000, encoding="utf-8")
        (writable / "AGENTS.md").write_text("协作规则", encoding="utf-8")
        (writable / ".env").write_text("secret", encoding="utf-8")
        (readonly / "notes").write_text("reference text", encoding="utf-8")
        options = ["--project", "app", str(writable), "--read-only-project", "docs", str(readonly)]
        replies = self.exchange(handshake() + [
            request(2, "tools/list"), call(3, "project_list"), call(4, "list_files"),
            call(5, "project_select", project_id=str(readonly)), call(6, "project_select", project_id="app"),
            call(7, "project_context"), call(8, "project_select", project_id="docs"),
            call(9, "read_text", path="../reference/notes"), call(10, "project_list"),
            call(11, "save_checkpoint", text="第一步", expected_version=None),
            call(12, "write_text", path="work", text="hello", expected_version=None)], options)
        self.assertIn("project_select", {t["name"] for t in replies[1]["result"]["tools"]})
        self.assertNotIn(str(self.root), str(replies))
        self.assertIsNone(tool_value(replies[2])["selected"])
        self.assertEqual(len(tool_value(replies[2])["projects"]), 2)
        for i in (3, 4, 7, 8):
            self.assertTrue(replies[i]["result"]["isError"])
        self.assertEqual(tool_value(replies[5])["project"]["name"], "app")
        context = tool_value(replies[6])
        self.assertNotIn(".env", str(context))
        self.assertEqual(context["documents"][0]["text"], "协作规则")
        self.assertTrue(context["documents"][1]["truncated"])
        self.assertEqual(len(context["documents"][1]["text"]), 8192)
        self.assertEqual(len(tool_value(replies[9])["projects"]), 1)
        replies = self.exchange(handshake() + [call(2, "project_select", project_id="docs"),
            call(3, "workspace_info"), call(4, "project_context"),
            call(5, "save_checkpoint", text="blocked", expected_version=None),
            call(6, "write_text", path="new", text="blocked", expected_version=None),
            call(7, "read_text", path="notes")], options)
        self.assertTrue(tool_value(replies[2])["read_only"])
        self.assertIsNone(tool_value(replies[3])["checkpoint"]["text"])
        self.assertTrue(replies[4]["result"]["isError"])
        self.assertTrue(replies[5]["result"]["isError"])
        self.assertEqual(tool_value(replies[6])["text"], "reference text")
        self.assertEqual([p.name for p in readonly.iterdir()], ["notes"])
        replies = self.exchange(handshake() + [call(2, "project_select", project_id="app"),
            call(3, "project_context"), call(4, "read_text", path="work"),
            call(5, "write_text", path="work", text="stale", expected_version=None)], options)
        self.assertEqual(tool_value(replies[2])["checkpoint"]["text"], "第一步")
        self.assertEqual(tool_value(replies[3])["text"], "hello")
        self.assertTrue(replies[4]["result"]["isError"])

    def test_invalid_project_configuration_fails_closed(self):
        root = str(self.root)
        sub = self.root / "sub"
        sub.mkdir()
        for options in [["--project", "app", "relative"], ["--project", "app", root, "--workspace", root],
                        ["--project", "app", root, "--read-only-project", "sub", str(sub)],
                        ["--project", "app", root, "--project", "app", root]]:
            with self.subTest(options=options):
                proc = subprocess.run([sys.executable, "-I", "-B", str(SERVER), *options],
                                      input=b"", stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=20)
                self.assertNotEqual(proc.returncode, 0)

    def test_protocol_negotiation_and_discovery(self):
        for offered, negotiated in [("2025-06-18", "2025-06-18"), ("2025-03-26", "2025-03-26"),
                                    ("2024-11-05", "2024-11-05"), ("unknown", "2025-06-18")]:
            with self.subTest(offered=offered):
                reply = self.exchange(handshake(offered) + [request(2, "tools/list"), call(3, "workspace_info")])
                self.assertEqual([item["id"] for item in reply], [1, 2, 3])
                self.assertEqual(reply[0]["result"]["protocolVersion"], negotiated)
                self.assertIn("tools", reply[0]["result"]["capabilities"])
                self.assertEqual({t["name"] for t in reply[1]["result"]["tools"]},
                                 {"workspace_info", "list_files", "read_text", "write_text",
                                  "save_checkpoint", "load_checkpoint"})
                self.assertEqual(tool_value(reply[2])["workspace"], self.root.name)

    def test_errors_leave_stream_usable(self):
        replies = self.exchange([request(10, "tools/list"), b"wrong", b"\xff",
                                 b"x" * (2 * 1024 * 1024 + 10)] + handshake() +
                                [request(2, "unknown"), call(3, "unknown"),
                                 call(4, "read_text", path="../outside"),
                                 {"jsonrpc": "2.0", "method": "notifications/unknown"},
                                 request("ok", "ping")])
        self.assertEqual([r["error"]["code"] for r in replies[:4]], [-32002, -32700, -32700, -32600])
        self.assertEqual([r["id"] for r in replies[4:]], [1, 2, 3, 4, "ok"])
        self.assertEqual(replies[5]["error"]["code"], -32601)
        self.assertEqual(replies[6]["error"]["code"], -32602)
        self.assertIs(replies[7]["result"]["isError"], True)
        self.assertEqual(replies[8]["result"], {})

    def test_disconnect_resume_and_compare_versions(self):
        text = "第一步已经完成\n"
        reply = self.exchange(handshake() + [call(2, "load_checkpoint"),
                                            call(3, "write_text", path="进度.txt", text=text, expected_version=None),
                                            call(4, "save_checkpoint", text="校对进度.txt", expected_version=None)])
        self.assertIsNone(tool_value(reply[1])["version"])
        file_version = tool_value(reply[2])["version"]
        checkpoint_version = tool_value(reply[3])["version"]
        reply = self.exchange(handshake() + [call(2, "load_checkpoint"), call(3, "read_text", path="进度.txt"),
                                            call(4, "save_checkpoint", text="过期更新", expected_version=None),
                                            call(5, "save_checkpoint", text="校对完成", expected_version=checkpoint_version)])
        self.assertEqual(tool_value(reply[1]), {"text": "校对进度.txt", "version": checkpoint_version})
        self.assertEqual(tool_value(reply[2]), {"text": text, "version": file_version})
        self.assertIs(reply[3]["result"]["isError"], True)
        self.assertNotEqual(tool_value(reply[4])["version"], checkpoint_version)

    def test_march_batch(self):
        reply = self.exchange(handshake("2025-03-26") + [[request("a", "ping"), request("b", "ping")]])
        self.assertEqual([item["id"] for item in reply[1]], ["a", "b"])

    def test_reply_arrives_while_stdin_is_open(self):
        with subprocess.Popen([sys.executable, "-I", "-B", str(SERVER), "--workspace", str(self.root)],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE) as proc, ThreadPoolExecutor(1) as reader:
            try:
                proc.stdin.write(json.dumps(handshake()[0]).encode() + b"\n")
                proc.stdin.flush()
                reply = reader.submit(proc.stdout.readline).result(timeout=10)
                self.assertEqual(json.loads(reply)["result"]["protocolVersion"], "2025-06-18")
            finally:
                proc.stdin.close()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()


if __name__ == "__main__":
    unittest.main()
