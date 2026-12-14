#!/usr/bin/env python3
"""Local administration of a LAN-only xrdp host on Debian or Ubuntu."""

import argparse
import base64
import getpass
import hashlib
import hmac
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import time


CONFIG = Path("/etc/lan-desktop")
XRDP = Path("/etc/xrdp")
READY = CONFIG / "ready"
CERT = CONFIG / "server.crt"
KEY = CONFIG / "server.key"
GROUP = "lan-desktop-users"
TABLE = "lan_desktop_rdp"
PRIVATE = [ipaddress.IPv4Network(net) for net in
           ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")]


def run(*args, capture=False, check=True):
    return subprocess.run(args, check=check, text=True,
                          stdout=subprocess.PIPE if capture else None)


def lan_interface(address, interfaces):
    ip = ipaddress.IPv4Address(address)
    matches = []
    for interface in interfaces:
        flags = interface["flags"]
        if "UP" not in flags or "LOOPBACK" in flags or "POINTOPOINT" in flags:
            continue
        for addr in interface["addr_info"]:
            if addr["family"] != "inet" or addr["local"] != str(ip):
                continue
            net = ipaddress.IPv4Interface((ip, addr["prefixlen"])).network
            if (net.prefixlen > 30 or ip in (net.network_address, net.broadcast_address)
                    or not any(net.subnet_of(private) for private in PRIVATE)):
                raise ValueError("请选择普通私有 IPv4 局域网中的主机地址。")
            name = interface["ifname"]
            if not re.fullmatch(r"[A-Za-z0-9_.:-]{1,15}", name):
                raise ValueError("网络接口名称不受支持。")
            matches.append((name, str(ip), str(net)))
    if len(matches) != 1:
        raise ValueError("地址必须属于本机唯一一个已启用的局域网接口。用 ip -br -4 addr 查看。")
    return matches[0]


def firewall_rules(interface, address, network):
    # One nft transaction. Replacing our own table leaves other filters intact.
    broadcast = ipaddress.IPv4Network(network).broadcast_address
    return f"""add table inet {TABLE}
delete table inet {TABLE}
table inet {TABLE} {{
    chain input {{
        type filter hook input priority -10; policy accept;
        iifname "{interface}" ip saddr {network} ip daddr {address} tcp dport 3389 accept
        tcp dport 3389 drop
        udp dport 3389 drop
        iifname "{interface}" ip saddr {network} ip daddr {broadcast} udp dport 45833 accept
        udp dport 45833 drop
    }}
}}
"""


def edit_ini(source, options, keep=None):
    """Set named options while preserving repeated Xorg 'param=' directives."""
    output = []
    section = None
    seen = set()

    def finish():
        if section in options:
            output.extend(f"{name}={value}" for name, value in options[section].items())

    for line in source.splitlines():
        header = re.fullmatch(r"\s*\[([^\]]+)\]\s*(?:[;#].*)?", line)
        if header:
            finish()
            section = header[1].lower()
            if section in seen:
                raise ValueError(f"配置中存在重复段 [{section}]。")
            seen.add(section)
        if section and keep is not None and section not in keep:
            continue
        option = re.match(r"\s*([^;#=\s]+)\s*=", line)
        if option and option[1].lower() in {k.lower() for k in options.get(section, {})}:
            continue
        output.append(line)
    finish()
    for section in options.keys() - seen:
        output.append(f"[{section}]")
        finish()
    return "\n".join(output) + "\n"


def updated_configs(address, main, sesman):
    if not re.search(r"(?im)^\s*\[Xorg\]\s*$", main):
        raise ValueError("xrdp 软件包缺少 Xorg 会话定义。")
    channels = ("rdpdr", "rdpsnd", "drdynvc", "cliprdr", "rail", "xrdpvr", "tcutils")
    main_options = {
        "globals": {
            "port": f"tcp://{address}:3389", "security_layer": "tls",
            "ssl_protocols": "TLSv1.2, TLSv1.3", "certificate": str(CERT),
            "key_file": str(KEY), "allow_channels": "false", "autorun": "Xorg",
        },
        "channels": dict.fromkeys(channels, "false"),
        "xorg": {"ip": "127.0.0.1", "port": "-1", "username": "ask", "password": "ask"},
    }
    main = edit_ini(main, main_options,
                    keep={"globals", "logging", "loggingperlogger", "channels", "xorg"})
    session_options = {
        "globals": {"EnableUserWindowManager": "false",
                    "DefaultWindowManager": "lan-desktop-wm.sh"},
        "security": {"AllowRootLogin": "false", "TerminalServerUsers": GROUP,
                     "AlwaysGroupCheck": "true", "RestrictOutboundClipboard": "all",
                     "RestrictInboundClipboard": "all"},
        "sessions": {"KillDisconnected": "false", "DisconnectedTimeLimit": "0",
                     "Policy": "Default"},
    }
    # xrdp 0.9 has a TCP sesman socket. Newer releases use a Unix-domain socket.
    if re.search(r"(?im)^\s*ListenAddress\s*=", sesman):
        session_options["globals"]["ListenAddress"] = "127.0.0.1"
    return main, edit_ini(sesman, session_options)


def write_file(path, content, mode=0o644):
    path.parent.mkdir(mode=0o755, parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as temp:
        temporary = Path(temp.name)
    try:
        temporary.write_text(content, encoding="utf-8")
        temporary.chmod(mode)
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


def certificate(address):
    if CERT.exists() and KEY.exists():
        valid = run("openssl", "x509", "-in", CERT, "-checkend", "604800",
                    "-noout", capture=True, check=False)
        san = run("openssl", "x509", "-in", CERT, "-ext", "subjectAltName",
                  "-noout", capture=True).stdout
        if valid.returncode == 0 and re.search(
                rf"\bIP Address:{re.escape(address)}(?=\s|,|$)", san):
            public_cert = run("openssl", "x509", "-in", CERT, "-pubkey",
                              "-noout", capture=True).stdout
            public_key = run("openssl", "pkey", "-in", KEY, "-pubout", capture=True).stdout
            if public_cert == public_key:
                return
    with tempfile.TemporaryDirectory(dir=CONFIG) as temp:
        key, cert = Path(temp) / "key", Path(temp) / "cert"
        run("openssl", "req", "-x509", "-newkey", "rsa:3072", "-nodes", "-sha256",
            "-days", "365", "-subj", f"/CN={address}", "-addext",
            f"subjectAltName=IP:{address}", "-addext", "extendedKeyUsage=serverAuth",
            "-addext", "basicConstraints=critical,CA:FALSE", "-addext",
            "keyUsage=critical,digitalSignature,keyEncipherment", "-keyout", key, "-out", cert)
        key.chmod(0o600)
        key.replace(KEY)
        cert.replace(CERT)


def verify_service_credentials(service_gid):
    # Reapply modes even when reusing a certificate or recovering a partial install.
    os.chown(KEY, 0, service_gid)
    KEY.chmod(0o640)
    CERT.chmod(0o644)
    CONFIG.chmod(0o755)
    run("runuser", "-u", "xrdp", "--", "/usr/bin/python3", "-I", "-c",
        "import ssl,sys\n"
        "context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)\n"
        "context.load_cert_chain(sys.argv[1], sys.argv[2])", CERT, KEY)


def fingerprints():
    for algorithm in ("-sha256", "-sha1"):
        run("openssl", "x509", "-in", CERT, "-noout", "-fingerprint", algorithm)
    run("openssl", "x509", "-in", CERT, "-noout", "-enddate")


def install_discovery():
    responder = Path(__file__).with_name("discover.py").read_text(encoding="utf-8")
    write_file(CONFIG / "discover.py", responder)
    write_file(Path("/etc/systemd/system/lan-desktop-discovery.service"), """[Unit]
Description=LAN Desktop independent session discovery
BindsTo=xrdp.service
PartOf=xrdp.service
After=xrdp.service
ConditionPathExists=/etc/lan-desktop/ready

[Service]
ExecStart=/usr/bin/python3 -IB /etc/lan-desktop/discover.py
DynamicUser=yes
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
Restart=on-failure
RestartSec=3s

[Install]
WantedBy=xrdp.service
""")
    run("systemctl", "daemon-reload")
    run("systemctl", "enable", "lan-desktop-discovery.service")


def setup(address):
    import grp
    import platform
    release = platform.freedesktop_os_release()
    if (release.get("ID"), release.get("VERSION_ID")) not in {
            ("debian", "12"), ("ubuntu", "22.04"), ("ubuntu", "24.04")}:
        raise ValueError("本安装程序支持 Debian 12、Ubuntu 22.04 和 Ubuntu 24.04。")
    if not Path("/run/systemd/system").is_dir():
        raise ValueError("请在使用 systemd 的完整 Linux 主机或虚拟机内运行。")
    links = json.loads(run("ip", "-j", "-4", "addr", "show", capture=True).stdout)
    interface, address, network = lan_interface(address, links)
    marker = CONFIG / "managed-v1"
    if not marker.is_file():
        if (XRDP / "xrdp.ini").exists() or CONFIG.exists():
            raise ValueError("发现已有的 xrdp 或局域网桌面配置。请使用一台专用的全新虚拟机。")
        if run("getent", "group", GROUP, capture=True, check=False).returncode == 0:
            raise ValueError(f"发现已有同名组 {GROUP}。请使用专用主机。")
        write_file(marker, "lan-desktop\n")
    print(f"被控端 {address}，接口 {interface}，允许来源 {network}", flush=True)
    run("apt-get", "update")
    run("apt-get", "install", "-y", "--no-install-recommends", "nftables")

    # Package post-install hooks can start services. Install the readiness gate
    # and source filter before xrdp is first unpacked or restarted.
    READY.unlink(missing_ok=True)
    if (XRDP / "xrdp.ini").exists():
        run("systemctl", "stop", "xrdp.service")
    rules = CONFIG / "input.nft"
    write_file(rules, firewall_rules(interface, address, network))
    run("nft", "-f", rules)
    nft_conf = Path("/etc/nftables.conf")
    include = f'include "{rules}"'
    nft_text = nft_conf.read_text(encoding="utf-8")
    if include not in (line.strip() for line in nft_text.splitlines()):
        write_file(nft_conf, nft_text.rstrip() + "\n\n" + include + "\n",
                   nft_conf.stat().st_mode & 0o777)
    write_file(Path("/etc/systemd/system/xrdp.service.d/lan-desktop.conf"),
               "[Unit]\nAfter=network-online.target nftables.service ufw.service firewalld.service\n"
               "Wants=network-online.target\nConditionPathExists=/etc/lan-desktop/ready\n"
               f"[Service]\nExecStartPre=+{shutil.which('nft')} -f {rules}\n")
    run("systemctl", "daemon-reload")
    run("apt-get", "install", "-y", "--no-install-recommends", "xrdp", "xorgxrdp",
        "xfce4", "xfce4-terminal", "dbus-x11", "xauth", "openssl")
    try:
        grp.getgrnam(GROUP)
    except KeyError:
        run("groupadd", "--system", GROUP)
    certificate(address)
    verify_service_credentials(grp.getgrnam("xrdp").gr_gid)
    main_ini, sesman_ini = XRDP / "xrdp.ini", XRDP / "sesman.ini"
    main, sesman = updated_configs(address, main_ini.read_text(), sesman_ini.read_text())
    write_file(main_ini, main)
    write_file(sesman_ini, sesman)
    write_file(XRDP / "lan-desktop-wm.sh",
               "#!/bin/sh\nunset DBUS_SESSION_BUS_ADDRESS\n"
               "exec /usr/bin/dbus-run-session -- /usr/bin/startxfce4\n", 0o755)
    write_file(CONFIG / "network.json", json.dumps(
        {"interface": interface, "address": address, "network": network}) + "\n")
    install_discovery()
    run("systemctl", "enable", "xrdp.service")
    run("systemctl", "stop", "xrdp-sesman.service")
    write_file(READY, "configured\n")
    try:
        run("systemctl", "start", "xrdp-sesman.service", "xrdp.service")
        deadline = time.monotonic() + 5
        while True:
            listeners = run("ss", "-H", "-ltn", "sport", "=", ":3389", capture=True).stdout
            bound = {line.split()[3] for line in listeners.splitlines() if line.split()}
            if bound or time.monotonic() >= deadline:
                break
            time.sleep(0.2)
        if bound != {f"{address}:3389"}:
            raise ValueError(f"监听地址验证失败：{sorted(bound)}")
    except BaseException:
        READY.unlink(missing_ok=True)
        run("systemctl", "stop", "xrdp.service", check=False)
        raise
    print(f"已启动，地址 {address}:3389。每台控制端分配一个独立账号。")
    if run("systemctl", "is-active", "--quiet", "lan-desktop-discovery.service", check=False).returncode:
        print("设备发现尚未就绪。可在控制端手动输入地址，用 status 查看服务状态。")
    fingerprints()


def add_user(username):
    import pwd
    if not re.fullmatch(r"[a-z][a-z0-9_-]{0,30}", username):
        raise ValueError("账号名须以小写字母开头，仅含小写字母、数字、下划线或短横线，最长 31 位。")
    home = Path("/home") / username
    pending = CONFIG / ("pending-" + username)
    try:
        user = pwd.getpwnam(username)
    except KeyError:
        if os.path.lexists(home):
            raise ValueError("此账户名已有家目录，请选择其他名称。")
        # Write before useradd so an interrupted registration can safely resume.
        token = "LanDesktop-" + secrets.token_hex(16)
        write_file(pending, token, 0o600)
        run("useradd", "--create-home", "--home-dir", str(home), "--user-group",
            "--expiredate", "1970-01-02", "--comment", token, "--shell", "/bin/bash",
            "-K", "UMASK=077", username)
    else:
        if (not pending.is_file() or user.pw_dir != str(home)
                or user.pw_gecos != pending.read_text(encoding="utf-8")):
            raise ValueError("该账号已存在，请为新的控制端使用独立账号。")
    home.chmod(0o700)
    print(f"请为 {username} 设置密码。若中断，可重新登记同一账户名。", flush=True)
    run("passwd", username)
    # Keep the login expired until password setup and group assignment have succeeded.
    run("usermod", "--append", "--groups", GROUP, username)
    run("usermod", "--expiredate", "", "--comment", "", username)
    pending.unlink(missing_ok=True)
    print(f"账号 {username} 可登录自己的桌面。")


def registration_password_matches(password):
    salt = base64.b64decode("oaFCZK/tghOFrA88dKfsCg==")
    expected = base64.b64decode("bHPyatGULSb3Ff6+ZL8zVD5CPGFq1rcXP6/Q60mTUgo=")
    digest = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, 100000)
    return hmac.compare_digest(digest, expected)


def registered_accounts():
    import grp
    import pwd
    names = []
    for name in sorted(grp.getgrnam(GROUP).gr_mem):
        try:
            user = pwd.getpwnam(name)
        except KeyError:
            continue
        pending = CONFIG / ("pending-" + name)
        if pending.is_file() and user.pw_gecos == pending.read_text(encoding="utf-8"):
            continue
        names.append(name)
    return names


def register_accounts(username=None):
    if not READY.is_file():
        raise ValueError("请先完成 setup。")
    if not registration_password_matches(getpass.getpass("请输入管理员密码：")):
        raise ValueError("管理员密码错误。")
    if username is not None:
        add_user(username)
        return
    while True:
        print("已登记的共享账户：" + ("、".join(registered_accounts()) or "暂无"))
        username = input("新增账户名（直接回车退出）：").strip()
        if not username:
            return
        try:
            add_user(username)
        except (ValueError, OSError, subprocess.CalledProcessError) as error:
            print(f"登记未完成：{error}", file=sys.stderr)


def status():
    if not READY.exists():
        raise ValueError("被控端尚未配置完成。")
    network = json.loads((CONFIG / "network.json").read_text())
    print(f"被控端 {network['address']}:3389  接口 {network['interface']}  "
          f"来源 {network['network']}", flush=True)
    run("systemctl", "is-active", "xrdp.service", "xrdp-sesman.service",
        "lan-desktop-discovery.service", check=False)
    run("ss", "-ltn", "sport", "=", ":3389")
    run("nft", "list", "table", "inet", TABLE)
    fingerprints()
    print("已分配账号及系统登录会话", flush=True)
    run("getent", "group", GROUP)
    run("loginctl", "list-sessions", "--no-pager")


def main():
    parser = argparse.ArgumentParser(description="局域网独立桌面被控端")
    commands = parser.add_subparsers(dest="action", required=True)
    commands.add_parser("setup", help="配置被控端").add_argument("address", help="被控端局域网 IPv4")
    commands.add_parser("add-user", help="为控制端新增独立账号").add_argument("username")
    commands.add_parser("register", help="打开共享账户登记表")
    commands.add_parser("status", help="查看监听地址、连接范围、证书和会话")
    args = parser.parse_args()
    if sys.platform != "linux" or os.geteuid() != 0:
        parser.exit(1, "请在 Linux 被控端以 sudo 运行。\n")
    import fcntl
    with open("/run/lan-desktop.lock", "a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        if args.action == "setup":
            setup(args.address)
        elif args.action in ("register", "add-user"):
            register_accounts(getattr(args, "username", None))
        else:
            status()


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f"操作未完成：{error}")
    except (EOFError, KeyboardInterrupt):
        sys.exit("操作已取消。")
