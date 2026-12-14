import contextlib
import io
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, call, patch


host = runpy.run_path(str(Path(__file__).resolve().parents[1] / "lan-desktop.py"))
register = host["register_accounts"]
create = host["add_user"]


class RegistrationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.folder = Path(self.temp.name)
        ready = self.folder / "ready"
        ready.touch()
        self.stack = contextlib.ExitStack()
        self.addCleanup(self.stack.close)
        self.stack.enter_context(patch.dict(register.__globals__, CONFIG=self.folder, READY=ready))
        self.stack.enter_context(contextlib.redirect_stdout(io.StringIO()))

    def test_denied_password_blocks_both_entry_points(self):
        with patch.object(host["getpass"], "getpass", return_value="wrong test password"), \
                patch.dict(register.__globals__, registered_accounts=Mock(), add_user=Mock()):
            for name in (None, "desk01"):
                with self.assertRaisesRegex(ValueError, "管理员密码错误"):
                    register(name)
            register.__globals__["registered_accounts"].assert_not_called()
            register.__globals__["add_user"].assert_not_called()

    def test_one_login_can_register_multiple_users(self):
        create_account = Mock()
        listing = Mock(side_effect=[["old"], ["old", "desk01"], ["old", "desk01", "desk02"]])
        with patch.object(host["getpass"], "getpass", return_value="test input") as prompt, \
                patch.dict(register.__globals__, registration_password_matches=Mock(return_value=True),
                           add_user=create_account, registered_accounts=listing), \
                patch("builtins.input", side_effect=["desk01", "desk02", ""]):
            register()
            prompt.assert_called_once()
            self.assertEqual(create_account.call_args_list, [call("desk01"), call("desk02")])
            self.assertEqual(listing.call_count, 3)

    def test_interrupted_setup_resumes_only_its_own_expired_user(self):
        pwd = Mock()
        pwd.getpwnam.side_effect = KeyError
        command = Mock()

        def interrupt(*args):
            if args[0] == "passwd":
                raise subprocess.CalledProcessError(1, args)

        command.side_effect = interrupt
        with patch.dict(sys.modules, pwd=pwd), patch.dict(create.__globals__, run=command), \
                patch("os.path.lexists", return_value=False), patch.object(Path, "chmod"):
            with self.assertRaises(subprocess.CalledProcessError):
                create("desk01")
            first, second = [c.args for c in command.call_args_list]
            self.assertEqual(first[0], "useradd")
            self.assertEqual(first[first.index("--expiredate") + 1], "1970-01-02")
            self.assertEqual(second, ("passwd", "desk01"))
            self.assertNotIn("--groups", first)
            token = (self.folder / "pending-desk01").read_text()
            self.assertEqual(first[first.index("--comment") + 1], token)
            pwd.getpwnam.side_effect = None
            pwd.getpwnam.return_value = SimpleNamespace(pw_dir=str(Path("/home/desk01")), pw_gecos="existing")
            command.reset_mock()
            command.side_effect = None
            with self.assertRaisesRegex(ValueError, "账号已存在"):
                create("desk01")
            command.assert_not_called()
            pwd.getpwnam.return_value.pw_gecos = token
            create("desk01")
            self.assertEqual(command.call_args_list, [
                call("passwd", "desk01"),
                call("usermod", "--append", "--groups", host["GROUP"], "desk01"),
                call("usermod", "--expiredate", "", "--comment", "", "desk01")])
            self.assertFalse((self.folder / "pending-desk01").exists())

    def test_preserve_existing_home(self):
        pwd = Mock()
        pwd.getpwnam.side_effect = KeyError
        command = Mock()
        with patch.dict(sys.modules, pwd=pwd), patch.dict(create.__globals__, run=command), \
                patch("os.path.lexists", return_value=True), patch.object(Path, "chmod") as chmod:
            with self.assertRaisesRegex(ValueError, "已有家目录"):
                create("desk01")
            command.assert_not_called()
            chmod.assert_not_called()

    def test_legacy_accounts_visible_but_partial_registration_hidden(self):
        grp, pwd = Mock(), Mock()
        grp.getgrnam.return_value.gr_mem = ["old", "znew", "pending"]
        pwd.getpwnam.return_value.pw_gecos = "test token"
        (self.folder / "pending-pending").write_text("test token")
        with patch.dict(sys.modules, grp=grp, pwd=pwd):
            self.assertEqual(host["registered_accounts"](), ["old", "znew"])


if __name__ == "__main__":
    unittest.main()
