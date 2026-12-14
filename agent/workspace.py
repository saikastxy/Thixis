"""Host-side, versioned operations on administrator-selected workspaces."""

import ctypes
import errno
import hashlib
import heapq
import os
import platform
import re
import stat
import time
import unicodedata
import uuid
from collections import namedtuple
from contextlib import ExitStack, contextmanager

if os.name == "nt":
    import msvcrt
    from ctypes import wintypes
else:
    import fcntl
    # RENAME_NOREPLACE is available on the supported Debian and Ubuntu hosts.
    _rename_new = ctypes.CDLL(None, use_errno=True).renameat2
    _rename_new.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
    _rename_new.restype = ctypes.c_int


MAX_TEXT = 256 * 1024
MAX_CHECKPOINT = 16 * 1024
PAGE_SIZE = 100
STATE_DIR = ".lan-desktop-agent"
ACCESS_ACL = "system.posix_acl_access"
_Access = namedtuple("_Access", "uid gid mode acl")
RESERVED = re.compile(r"CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]", re.I)


class WorkspaceError(ValueError):
    pass


def _tool(name, description, properties=None, required=()):
    return {"name": name, "description": description,
            "inputSchema": {"type": "object", "properties": properties or {},
                            "required": list(required), "additionalProperties": False}}


_PATH = {"type": "string", "description": "Relative path with / separators."}
_TEXT = {"type": "string"}
_VERSION = {"type": ["string", "null"], "pattern": "^[0-9a-f]{64}$",
            "description": "Last observed SHA-256, or explicit null to create only."}
TOOLS = [
    _tool("workspace_info", "Describe the host OS, Python runtime, and selected workspace."),
    _tool("list_files", "List up to 100 visible entries. Continue using next_after as after.",
          {"path": _PATH, "after": {"type": "string"}}),
    _tool("read_text", "Read a UTF-8 file (up to 256 KiB) with its SHA-256 version.",
          {"path": _PATH}, ["path"]),
    _tool("write_text", "Create or atomically replace UTF-8 text in an existing directory.",
          {"path": _PATH, "text": _TEXT, "expected_version": _VERSION},
          ["path", "text", "expected_version"]),
    _tool("load_checkpoint", "Read the shared task checkpoint. Null version means absent."),
    _tool("save_checkpoint", "Create or replace the current task checkpoint (up to 16 KiB UTF-8).",
          {"text": _TEXT, "expected_version": _VERSION}, ["text", "expected_version"]),
]

PROJECT_TOOLS = [
    _tool("project_list", "List host-authorized projects. After selection only the locked project is visible."),
    _tool("project_select", "Lock this session to one ID from project_list. Reconnect to switch.",
          {"project_id": _TEXT}, ["project_id"]),
    _tool("project_context", "Read permissions, root entries, project document excerpts and the shared checkpoint."),
] + TOOLS


def _valid_name(name):
    return (isinstance(name, str) and 0 < len(name) <= 255 and not name.startswith(".")
            and not name.endswith((" ", ".")) and not any(c in '<>:"/\\|?*' for c in name)
            and not any(unicodedata.category(c) in ("Cc", "Cf", "Cs") for c in name)
            and not RESERVED.fullmatch(name.split(".")[0].rstrip(" ")))


def _parts(path, allow_root=False):
    if allow_root and path == "":
        return []
    if not isinstance(path, str) or len(path) > 4096:
        raise WorkspaceError("Invalid workspace path.")
    parts = path.split("/")
    if len(parts) > 32 or not all(_valid_name(part) for part in parts):
        raise WorkspaceError("Use a relative path with ordinary, non-hidden names.")
    return parts


def _restricted(info):
    # Also reject Windows hidden/system entries and junctions.
    return stat.S_ISLNK(info.st_mode) or bool(getattr(info, "st_file_attributes", 0) & 0x406)


if os.name == "nt":
    _kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    _create = _kernel.CreateFileW
    _create.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                        wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
    _create.restype = wintypes.HANDLE
    _close = _kernel.CloseHandle
    _close.argtypes = [wintypes.HANDLE]
    _final_path = _kernel.GetFinalPathNameByHandleW
    _final_path.argtypes = [wintypes.HANDLE, wintypes.LPWSTR, wintypes.DWORD, wintypes.DWORD]
    _final_path.restype = wintypes.DWORD
    _replace_windows = _kernel.ReplaceFileW
    _replace_windows.argtypes = [wintypes.LPCWSTR, wintypes.LPCWSTR, wintypes.LPCWSTR, wintypes.DWORD,
                                 wintypes.LPVOID, wintypes.LPVOID]
    _replace_windows.restype = wintypes.BOOL

    def _open_windows(path, flags, directory=False, allow_alias=False):
        # Pin traversed directories without FILE_SHARE_DELETE. Open the reparse point
        # itself so substitution immediately before CreateFile cannot redirect the open.
        access = 0x80 if directory else 0x80000000  # READ_ATTRIBUTES or GENERIC_READ
        if flags & (os.O_RDWR | os.O_WRONLY):
            access |= 0x40000000  # GENERIC_WRITE
        creation = 3  # OPEN_EXISTING
        if flags & os.O_CREAT:
            creation = 1 if flags & os.O_EXCL else 4  # CREATE_NEW / OPEN_ALWAYS
        options = 0x00200000 | (0x02000000 if directory else 0)  # OPEN_REPARSE_POINT / BACKUP_SEMANTICS
        handle = _create(path, access, 3 if directory else 7, None, creation, options, None)
        if handle == ctypes.c_void_p(-1).value:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            if not allow_alias:
                # A DOS short name must not grant access to a hidden long name.
                buf = ctypes.create_unicode_buffer(32768)
                size = _final_path(handle, buf, len(buf), 0)
                if not 0 < size < len(buf) or os.path.normcase(os.path.basename(buf.value)) != os.path.normcase(os.path.basename(path)):
                    raise WorkspaceError("Aliases are outside the workspace interface.")
            return msvcrt.open_osfhandle(handle, (flags & (os.O_RDWR | os.O_WRONLY)) | os.O_BINARY)
        except BaseException:
            _close(handle)
            raise


class _Directory:
    """On POSIX, resolve relative to dirfds. On Windows, pin each ancestor."""

    def __init__(self, name, parent=None):
        self.name = name
        self.parent = parent
        self.path = os.path.join(parent.path, name) if parent else name

    def __enter__(self):
        if os.name == "nt":
            self.fd = _open_windows(self.path, os.O_RDONLY, directory=True, allow_alias=self.parent is None)
        else:
            self.fd = os.open(self.name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW,
                              dir_fd=self.parent.fd if self.parent else None)
        try:
            info = os.fstat(self.fd)
            if not stat.S_ISDIR(info.st_mode) or _restricted(info):
                raise WorkspaceError("Directory is hidden, linked, or unavailable.")
        except BaseException:
            os.close(self.fd)
            raise
        return self

    def __exit__(self, *exc):
        os.close(self.fd)

    def at(self, name):
        return os.path.join(self.path, name) if os.name == "nt" else name

    @property
    def relative(self):
        return {} if os.name == "nt" else {"dir_fd": self.fd}

    def file(self, name, flags, mode=0o600):
        # Avoid opening device nodes, pipes, and name surrogates. Also verify the
        # opened descriptor below so a checked name is not the source of authority.
        try:
            entry = os.stat(self.at(name), follow_symlinks=False, **self.relative)
        except FileNotFoundError:
            if not flags & os.O_CREAT:
                raise
        else:
            if not stat.S_ISREG(entry.st_mode) or _restricted(entry) or entry.st_nlink != 1:
                raise WorkspaceError("Only ordinary files with one link are supported.")
        if os.name == "nt":
            fd = _open_windows(self.at(name), flags)
        else:
            fd = os.open(name, flags | os.O_NOFOLLOW | os.O_NONBLOCK, mode, **self.relative)
        try:
            info = os.fstat(fd)
            if not stat.S_ISREG(info.st_mode) or _restricted(info) or info.st_nlink != 1:
                raise WorkspaceError("Only ordinary files with one link are supported.")
            return os.fdopen(fd, "r+b" if flags & os.O_RDWR else "rb")
        except BaseException:
            os.close(fd)
            raise

    def entries(self, after):
        with os.scandir(self.path if os.name == "nt" else self.fd) as entries:
            for entry in entries:
                if entry.name <= after or not _valid_name(entry.name):
                    continue
                try:
                    info = os.stat(self.at(entry.name), follow_symlinks=False, **self.relative)
                except FileNotFoundError:
                    continue
                if _restricted(info):
                    continue
                if stat.S_ISDIR(info.st_mode):
                    yield entry.name, "directory"
                elif stat.S_ISREG(info.st_mode) and info.st_nlink == 1:
                    yield entry.name, "file"


def _posix_access(fd):
    info = os.fstat(fd)
    try:
        acl = os.getxattr(fd, ACCESS_ACL)
    except OSError as exc:
        if exc.errno not in (errno.ENODATA, errno.ENOTSUP):
            raise WorkspaceError("Cannot read the original POSIX ACL; update refused.") from None
        acl = None
    return _Access(info.st_uid, info.st_gid, stat.S_IMODE(info.st_mode), acl)


def _restore_posix_access(fd, original):
    # The group mode bits of an extended ACL are the ACL mask. Applying those
    # bits alone could grant the owning group rights reserved for a named user.
    failure = "Cannot preserve the file owner, group, mode and POSIX ACL; update refused."
    try:
        staged = _posix_access(fd)
        if (staged.uid, staged.gid) != (original.uid, original.gid):
            os.fchown(fd, original.uid, original.gid)
        if original.acl != staged.acl:
            if original.acl is None:
                os.removexattr(fd, ACCESS_ACL)
            else:
                os.setxattr(fd, ACCESS_ACL, original.acl)
        os.fchmod(fd, original.mode)
        if _posix_access(fd) != original:
            raise WorkspaceError(failure)
    except OSError:
        raise WorkspaceError(failure) from None


def _read(folder, name, limit, for_update=False):
    # Opening with write access checks the existing file's ACL/mode before an
    # atomic directory-entry replacement, which on its own only requires directory access.
    with folder.file(name, os.O_RDWR if for_update else os.O_RDONLY) as stream:
        info = os.fstat(stream.fileno())
        if for_update and not info.st_mode & 0o222:
            raise WorkspaceError("File is read-only.")
        if info.st_size > limit:
            raise WorkspaceError("File exceeds the byte limit.")
        access = info.st_mode  # Windows uses ReplaceFileW to retain access rights.
        if for_update and os.name != "nt":
            access = _posix_access(stream.fileno())
            if access.mode & 0o7000:
                raise WorkspaceError("Files with special permission bits cannot be replaced.")
        data = stream.read(limit + 1)
    if len(data) > limit:
        raise WorkspaceError("File exceeds the byte limit.")
    if b"\x00" in data:
        raise WorkspaceError("Only UTF-8 text without NUL is supported.")
    return data.decode("utf-8"), hashlib.sha256(data).hexdigest(), access


@contextmanager
def _locked(state):
    # Kernel-managed advisory lock is released even when the SSH session is killed.
    with state.file("lock", os.O_RDWR | os.O_CREAT) as lock:
        deadline = time.monotonic() + 5
        while True:
            try:
                if os.name == "nt":
                    msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    fcntl.flock(lock.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except OSError:
                if time.monotonic() >= deadline:
                    raise WorkspaceError("Workspace is busy. Retry the operation.")
                time.sleep(0.04)
        yield


def _publish_new(folder, temp, name):
    if os.name == "nt":
        os.rename(folder.at(temp), folder.at(name))  # Windows refuses an existing destination.
    elif _rename_new(folder.fd, os.fsencode(temp), folder.fd, os.fsencode(name), 1) != 0:
        number = ctypes.get_errno()
        raise OSError(number, os.strerror(number))


def _publish_update(folder, temp, name):
    if os.name == "nt":
        # ReplaceFileW keeps the existing target's DACL. Require the ACL merge to succeed.
        if not _replace_windows(folder.at(name), folder.at(temp), None, 0, None, None):
            raise ctypes.WinError(ctypes.get_last_error())
    else:
        os.replace(temp, name, src_dir_fd=folder.fd, dst_dir_fd=folder.fd)


def _replace(folder, name, data, previous_access, private):
    temp = ".lan-agent-" + uuid.uuid4().hex + ".tmp"
    temp_mode = 0o600 if private or previous_access is not None else 0o660
    stream = folder.file(temp, os.O_CREAT | os.O_EXCL | os.O_RDWR, temp_mode)
    try:
        with stream:
            stream.write(data)
            stream.flush()
            if previous_access is not None and os.name != "nt":
                _restore_posix_access(stream.fileno(), previous_access)
            os.fsync(stream.fileno())
        if previous_access is None:
            try:
                _publish_new(folder, temp, name)
            except FileExistsError:
                raise WorkspaceError("Version conflict. Read the latest version before writing.") from None
        else:
            _publish_update(folder, temp, name)
        if os.name != "nt":
            os.fsync(folder.fd)
    finally:
        try:
            os.unlink(folder.at(temp), **folder.relative)
        except FileNotFoundError:
            pass


class Workspace:
    tools = TOOLS

    def __init__(self, root):
        self.root = os.path.abspath(os.fspath(root))
        home = os.path.expanduser("~")
        if self.root == os.path.dirname(self.root) or (os.path.isdir(home) and os.path.samefile(self.root, home)):
            raise WorkspaceError("Select a dedicated workspace directory.")
        with _Directory(self.root) as directory:
            self.identity = os.fstat(directory.fd)

    def call(self, name, arguments):
        tool = next((item for item in TOOLS if item["name"] == name), None)
        if not tool or not isinstance(arguments, dict):
            raise WorkspaceError("Unknown tool or invalid arguments.")
        schema = tool["inputSchema"]
        if arguments.keys() - schema["properties"].keys() or set(schema["required"]) - arguments.keys():
            raise WorkspaceError("Unexpected or missing arguments.")
        try:
            with ExitStack() as stack:
                return self._call(stack, name, arguments)
        except UnicodeError:
            raise WorkspaceError("Only valid UTF-8 text is supported.") from None
        except FileNotFoundError:
            raise WorkspaceError("File or directory does not exist.") from None
        except OSError:
            raise WorkspaceError("Workspace entry is inaccessible, linked, or in use.") from None

    def _call(self, stack, name, args):
        folder = root = stack.enter_context(_Directory(self.root))
        if not os.path.samestat(self.identity, os.fstat(root.fd)):
            raise WorkspaceError("Workspace directory changed. Reopen the session.")
        if name == "workspace_info":
            return {"workspace": os.path.basename(root.path), "os": platform.system(),
                    "os_version": platform.release(), "python_version": platform.python_version(),
                    "max_text_bytes": MAX_TEXT, "max_checkpoint_bytes": MAX_CHECKPOINT}

        checkpoint = name in ("load_checkpoint", "save_checkpoint")
        listing = name == "list_files"
        if checkpoint:
            filename = "checkpoint.txt"
        else:
            parts = _parts(args.get("path", ""), allow_root=listing)
            if not listing:
                filename = parts.pop()
            for component in parts:
                folder = stack.enter_context(_Directory(component, folder))
        if listing:
            after = args.get("after", "")
            if after != "" and not _valid_name(after):
                raise WorkspaceError("Invalid list cursor.")
            page = heapq.nsmallest(PAGE_SIZE + 1, folder.entries(after))
            return {"entries": [{"name": n, "kind": k} for n, k in page[:PAGE_SIZE]],
                    "next_after": page[PAGE_SIZE - 1][0] if len(page) > PAGE_SIZE else None}

        writing = name in ("write_text", "save_checkpoint")
        if writing or checkpoint:
            if writing:
                try:
                    os.mkdir(root.at(STATE_DIR), 0o700, **root.relative)
                except FileExistsError:
                    pass
            try:
                state = stack.enter_context(_Directory(STATE_DIR, root))
            except FileNotFoundError:
                if name == "load_checkpoint":
                    return {"text": None, "version": None}
                raise
            if checkpoint:
                folder = state
            if writing:
                stack.enter_context(_locked(state))

        limit = MAX_CHECKPOINT if checkpoint else MAX_TEXT
        try:
            old_text, version, access = _read(folder, filename, limit, for_update=writing)
        except FileNotFoundError:
            if not (writing or checkpoint):
                raise
            old_text, version, access = None, None, None
        if not writing:
            return {"text": old_text, "version": version}
        expected = args["expected_version"]
        if expected is not None and (not isinstance(expected, str) or not re.fullmatch("[0-9a-f]{64}", expected)):
            raise WorkspaceError("expected_version must be null or a lowercase SHA-256.")
        if version != expected:
            raise WorkspaceError("Version conflict. Read the latest version before writing.")
        value = args["text"]
        if not isinstance(value, str) or "\x00" in value:
            raise WorkspaceError("Supply UTF-8 text without NUL.")
        data = value.encode("utf-8")
        if len(data) > limit:
            raise WorkspaceError("Text exceeds the byte limit.")
        _replace(folder, filename, data, access, checkpoint)
        return {"version": hashlib.sha256(data).hexdigest()}


class ProjectSession:
    """Immutable host grants, one selection per stdio connection."""

    tools = PROJECT_TOOLS

    def __init__(self, writable, read_only):
        self.grants = {}
        self.selected = None
        names = set()
        roots = []
        for readonly, entries in ((False, writable), (True, read_only)):
            for name, directory in entries:
                if not _valid_name(name) or name.casefold() in names or len(self.grants) >= 32:
                    raise WorkspaceError("Choose up to 32 distinct, ordinary project names.")
                if not os.path.isabs(directory):
                    raise WorkspaceError("Project directories must use absolute paths.")
                workspace = Workspace(directory)
                root = os.path.normcase(os.path.realpath(workspace.root))
                if root != os.path.normcase(workspace.root):
                    raise WorkspaceError("Use the physical project path without aliases or linked ancestors.")
                for other in roots:
                    if os.path.splitdrive(root)[0] == os.path.splitdrive(other)[0] and (
                            os.path.commonpath([root, other]) in (root, other) or os.path.samefile(root, other)):
                        raise WorkspaceError("Project directories cannot overlap.")
                roots.append(root)
                names.add(name.casefold())
                self.grants[name] = (workspace, {"name": name, "project_id": name, "read_only": readonly})
        if not self.grants:
            raise WorkspaceError("Configure at least one project.")

    def call(self, name, arguments):
        if not isinstance(arguments, dict):
            raise WorkspaceError("Expected an arguments object.")
        if name in ("project_list", "project_context") and arguments:
            raise WorkspaceError("Unexpected arguments.")
        if name == "project_list":
            ids = self.grants if self.selected is None else [self.selected]
            return {"projects": [self.grants[key][1] for key in ids], "selected": self.selected}
        if name == "project_select":
            key = arguments.get("project_id")
            if set(arguments) != {"project_id"} or not isinstance(key, str) or key not in self.grants:
                raise WorkspaceError("Select an authorized ID from project_list.")
            if self.selected is not None and key != self.selected:
                raise WorkspaceError("Project already selected. Reconnect to switch.")
            self.selected = key
            return {"project": self.grants[key][1]}
        if self.selected is None:
            raise WorkspaceError("Call project_list and project_select first.")
        workspace, project = self.grants[self.selected]
        if project["read_only"] and name in ("write_text", "save_checkpoint"):
            raise WorkspaceError("Project is read-only.")
        if name == "project_context":
            documents = []
            for filename in ("AGENTS.md", "README.md", "CONTRIBUTING.md"):
                try:
                    doc = workspace.call("read_text", {"path": filename})
                except WorkspaceError:
                    continue
                documents.append({"path": filename, "text": doc["text"][:8192],
                                  "truncated": len(doc["text"]) > 8192, "version": doc["version"]})
            return {"project": project, "root": workspace.call("list_files", {}), "documents": documents,
                    "checkpoint": workspace.call("load_checkpoint", {}), "max_text_bytes": MAX_TEXT,
                    "max_checkpoint_bytes": MAX_CHECKPOINT}
        result = workspace.call(name, arguments)
        if name == "workspace_info":
            result.update(workspace=self.selected, read_only=project["read_only"])
        return result
