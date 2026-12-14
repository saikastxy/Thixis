import hashlib
import multiprocessing
import os
import stat
import struct
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import workspace
from workspace import MAX_CHECKPOINT, MAX_TEXT, STATE_DIR, Workspace, WorkspaceError


def _contender(root, expected, start, results, text):
    workspace = Workspace(root)
    start.wait(10)
    try:
        workspace.call("write_text", {"path": "race", "text": text, "expected_version": expected})
        results.put("ok")
    except WorkspaceError as exc:
        results.put(str(exc))


class WorkspaceTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.base = Path(scratch.name)
        self.root = self.base / "work area"
        self.root.mkdir()
        self.w = Workspace(self.root)

    def write(self, path, text, version=None):
        return self.w.call("write_text", {"path": path, "text": text, "expected_version": version})["version"]

    def read(self, path):
        return self.w.call("read_text", {"path": path})

    def test_utf8_nested_file_and_conflicts(self):
        (self.root / "项目").mkdir()
        path = "项目/工作.md"
        text = "# 待办\r\n"
        digest = hashlib.sha256(text.encode()).hexdigest()
        self.assertEqual(self.write(path, text), digest)
        self.assertEqual(self.read(path), {"version": digest, "text": text})
        updated = self.write(path, "完成", digest)
        for stale in (None, digest):
            with self.assertRaisesRegex(WorkspaceError, "[Cc]onflict"):
                self.write(path, "覆盖", stale)
        self.assertEqual(self.read(path), {"version": updated, "text": "完成"})

    def test_checkpoint_persists_and_is_separate(self):
        self.assertEqual(self.w.call("load_checkpoint", {}), {"text": None, "version": None})
        self.write("checkpoint.txt", "user data")
        result = self.w.call("save_checkpoint", {"text": "next", "expected_version": None})
        second = Workspace(self.root)
        self.assertEqual(second.call("load_checkpoint", {}), {"text": "next", **result})
        with self.assertRaisesRegex(WorkspaceError, "[Cc]onflict"):
            second.call("save_checkpoint", {"text": "new", "expected_version": None})
        second.call("save_checkpoint", {"text": "new", "expected_version": result["version"]})
        self.assertEqual(self.w.call("load_checkpoint", {})["text"], "new")
        self.assertEqual(self.read("checkpoint.txt")["text"], "user data")
        self.assertEqual(self.w.call("list_files", {})["entries"], [{"name": "checkpoint.txt", "kind": "file"}])

    def test_path_and_argument_validation(self):
        for path in ("", ".", "..", "../escape", "nested/../../escape", "/abs", "C:/test",
                     "\\\\server\\share", "a\\b.txt", ".git/config", "nested//file", "s/",
                     STATE_DIR + "/lock", "x:stream", "con", "CON .txt", "aux.txt", "LPT¹.dat",
                     "abc.", "abc ", "a\nb", "thing\x00", "a/\u202ehi", [], None):
            with self.subTest(path=path), self.assertRaises(WorkspaceError):
                self.write(path, "blocked")
        for args in ({"text": "", "path": "xx"}, {"text": "", "path": "xx", "expected_version": False},
                     {"text": "", "path": "xx", "expected_version": "0" * 63}, {"path": "xx", "text": "",
                      "expected_version": None, "root": str(self.base)}):
            with self.subTest(args=args), self.assertRaises(WorkspaceError):
                self.w.call("write_text", args)
        with self.assertRaises(WorkspaceError):
            self.write("missing/child", "")
        with self.assertRaises(WorkspaceError):
            self.w.call("list_files", {"after": 4})

    def test_size_and_encoding(self):
        (self.root / "binary").write_bytes(b"\xff")
        (self.root / "nul").write_bytes(b"a\x00b")
        (self.root / "big").write_bytes(b"x" * (MAX_TEXT + 1))
        for name in ("binary", "nul", "big"):
            with self.assertRaises(WorkspaceError):
                self.read(name)
        self.write("limit.txt", "a" * MAX_TEXT)
        for value in ("界" * (MAX_TEXT // 3 + 1), "\x00", "\udcff", 17):
            with self.assertRaises(WorkspaceError):
                self.write("fail.txt", value)
        with self.assertRaises(WorkspaceError):
            self.w.call("save_checkpoint", {"text": "a" * (MAX_CHECKPOINT + 1), "expected_version": None})

    def test_paginated_listing(self):
        for i in range(103):
            (self.root / str(i).zfill(3)).touch()
        (self.root / ".hidden").touch()
        (self.root / "sub").mkdir()
        page = self.w.call("list_files", {})
        self.assertEqual(page["next_after"], "099")
        self.assertEqual(len(page["entries"]), 100)
        page = self.w.call("list_files", {"after": page["next_after"]})
        self.assertIsNone(page["next_after"])
        self.assertEqual([x["name"] for x in page["entries"]], ["100", "101", "102", "sub"])
        self.assertEqual(page["entries"][-1]["kind"], "directory")

    def test_linked_files_refused(self):
        outside = self.base / "outside"
        outside.write_text("private")
        os.link(outside, self.root / "alias")
        self.assertEqual(self.w.call("list_files", {})["entries"], [])
        with self.assertRaises(WorkspaceError):
            self.read("alias")
        with self.assertRaises(WorkspaceError):
            self.write("alias", "edit", hashlib.sha256(b"private").hexdigest())
        self.assertEqual(outside.read_text(), "private")

    def test_directory_link_refused(self):
        outside = self.base / "outside"
        outside.mkdir()
        (outside / "file").write_text("private")
        alias = self.root / "alias"
        if os.name == "nt":
            # A directory junction is available without the symbolic-link privilege.
            import _winapi
            _winapi.CreateJunction(str(outside), str(alias))
        else:
            alias.symlink_to(outside, target_is_directory=True)
        self.assertEqual(self.w.call("list_files", {})["entries"], [])
        with self.assertRaises(WorkspaceError):
            self.read("alias/file")
        with self.assertRaises(WorkspaceError):
            self.write("alias/new.txt", "edit")
        self.assertFalse((outside / "new.txt").exists())

    def test_interrupted_replace_retains_original(self):
        digest = self.write("file", "before")
        with patch("workspace._publish_update", side_effect=OSError("disk error")):
            with self.assertRaises(WorkspaceError):
                self.write("file", "after", digest)
        self.assertEqual(self.read("file")["text"], "before")
        self.assertEqual(sorted(x.name for x in self.root.iterdir()), [STATE_DIR, "file"])

    def test_create_only_preserves_desktop_file_appearing_during_write(self):
        publish = workspace._publish_new

        def desktop_writes_first(folder, temp, name):
            (self.root / name).write_bytes(b"desktop work")
            return publish(folder, temp, name)

        with patch("workspace._publish_new", side_effect=desktop_writes_first):
            with self.assertRaisesRegex(WorkspaceError, "[Cc]onflict"):
                self.write("new.txt", "agent work")
        self.assertEqual(self.read("new.txt")["text"], "desktop work")

    def test_read_only_target_and_replaced_root(self):
        path = self.root / "report"
        digest = self.write("report", "previous")
        path.chmod(0o444)
        try:
            with self.assertRaises(WorkspaceError):
                self.write("report", "changed", digest)
        finally:
            path.chmod(0o666)
        self.assertEqual(self.read("report")["text"], "previous")
        self.root.rename(self.base / "moved")
        self.root.mkdir()
        with self.assertRaisesRegex(WorkspaceError, "directory changed"):
            self.w.call("list_files", {})

    @unittest.skipUnless(sys.platform.startswith("linux"), "requires Linux POSIX ACLs")
    def test_preserve_linux_acl_and_discard_unrelated_parent_default(self):
        # group::--- but mask::rw-. Reconstructing access from the mode alone
        # would let every member of the owning group read and write the file.
        uid = 12345 if os.getuid() != 12345 else 12346
        unused = 0xffffffff
        entries = [(1, 6, unused), (2, 6, uid), (4, 0, unused), (16, 6, unused), (32, 0, unused)]
        acl = struct.pack("<I", 2) + b"".join(struct.pack("<HHI", *entry) for entry in entries)

        first = self.write("extended", "old")
        second = self.write("traditional", "old")
        extended, traditional = self.root / "extended", self.root / "traditional"
        traditional.chmod(0o640)
        os.setxattr(extended, workspace.ACCESS_ACL, acl)
        with open(extended, "rb") as stream:
            original = workspace._posix_access(stream.fileno())
        self.write("extended", "new", first)
        with open(extended, "rb") as stream:
            self.assertEqual(workspace._posix_access(stream.fileno()), original)

        os.setxattr(self.root, "system.posix_acl_default", acl)
        self.write("traditional", "new", second)
        self.assertNotIn(workspace.ACCESS_ACL, os.listxattr(traditional))
        self.assertEqual(stat.S_IMODE(traditional.stat().st_mode), 0o640)

        with patch("workspace.os.removexattr", side_effect=PermissionError()):
            with self.assertRaisesRegex(WorkspaceError, "Cannot preserve"):
                self.write("traditional", "other", self.read("traditional")["version"])
        self.assertEqual(self.read("traditional")["text"], "new")

    @unittest.skipUnless(sys.platform.startswith("linux"), "requires Linux file ownership")
    def test_linux_ownership_failure_leaves_original(self):
        digest = self.write("same-owner", "old")
        path = self.root / "same-owner"
        original = path.stat()
        # Exercise the error path without requiring the test account to chown
        # a fixture to a different user.
        actual_read = workspace._posix_access
        reads = []

        def snapshot(fd):
            access = actual_read(fd)
            reads.append(access)
            return access._replace(uid=access.uid + 1) if len(reads) == 1 else access

        with patch("workspace._posix_access", side_effect=snapshot), \
                patch("workspace.os.fchown", side_effect=PermissionError()):
            with self.assertRaisesRegex(WorkspaceError, "Cannot preserve"):
                self.write("same-owner", "new", digest)
        self.assertEqual(self.read("same-owner")["text"], "old")
        self.assertTrue(os.path.samestat(path.stat(), original))

    def test_concurrent_processes_reject_stale_version(self):
        digest = self.write("race", "base")
        ctx = multiprocessing.get_context("spawn")
        start, results = ctx.Event(), ctx.Queue()
        workers = [ctx.Process(target=_contender, args=(str(self.root), digest, start, results, str(i)))
                   for i in range(3)]
        try:
            for worker in workers:
                worker.start()
            start.set()
            outcomes = [results.get(timeout=15) for _ in workers]
            self.assertEqual(outcomes.count("ok"), 1)
            self.assertEqual(sum("conflict" in item.lower() for item in outcomes), 2)
            self.assertIn(self.read("race")["text"], ("0", "1", "2"))
        finally:
            for worker in workers:
                if worker.pid is not None:
                    worker.join(8)
                    if worker.is_alive():
                        worker.terminate()
                        worker.join()
            results.close()
            results.join_thread()


if __name__ == "__main__":
    unittest.main()
