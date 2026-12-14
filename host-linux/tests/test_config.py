"""Pure checks for address selection and the generated xrdp/nft configuration."""
from pathlib import Path
import os
import runpy
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


host = runpy.run_path(str(Path(__file__).resolve().parents[1] / "lan-desktop.py"))
select = host["lan_interface"]
configure = host["updated_configs"]


def interface(ip="192.168.12.34", prefix=24, name="enp1s0", flags=("UP", "BROADCAST")):
    return {"flags": flags, "ifname": name,
            "addr_info": [{"family": "inet", "local": ip, "prefixlen": prefix}]}


class NetworkTests(unittest.TestCase):
    def test_match_selected_link(self):
        interfaces = [interface(), interface("10.20.30.40", 20, "ens32")]
        self.assertEqual(select("10.20.30.40", interfaces),
                         ("ens32", "10.20.30.40", "10.20.16.0/20"))

    def test_reject_unsafe_scope(self):
        cases = [interface("192.168.12.0"), interface("192.168.12.255"),
                 interface("172.16.1.1", 8), interface("192.168.12.34", 32),
                 interface("100.64.1.1"), interface("127.0.0.1"),
                 interface(flags=("UP", "POINTOPOINT")), interface(flags=("BROADCAST",)),
                 interface(name='invalid"if')]
        for entry in cases:
            with self.subTest(entry=entry), self.assertRaises(ValueError):
                select(entry["addr_info"][0]["local"], [entry])

    def test_unknown_or_duplicate_address(self):
        for entries in ([], [interface(), interface(name="ens32")]):
            with self.subTest(entries=entries), self.assertRaises(ValueError):
                select("192.168.12.34", entries)

    def test_ipv4_exception_precedes_dual_stack_drop(self):
        rules = host["firewall_rules"](*select("192.168.12.34", [interface()]))
        allowed = 'iifname "enp1s0" ip saddr 192.168.12.0/24 ip daddr 192.168.12.34 tcp dport 3389 accept'
        self.assertIn(allowed, rules)
        self.assertLess(rules.index(allowed), rules.index("tcp dport 3389 drop"))
        self.assertIn("udp dport 3389 drop", rules)
        discover = 'iifname "enp1s0" ip saddr 192.168.12.0/24 ip daddr 192.168.12.255 udp dport 45833 accept'
        self.assertLess(rules.index(discover), rules.index("udp dport 45833 drop"))
        self.assertIn("table inet", rules)


class ConfigurationTests(unittest.TestCase):
    main = """[Globals]
port=3389
security_layer=negotiate
[Xorg]
lib=libxup.so
port=-1
[Xvnc]
ip=ask
[vnc-any]
lib=libvnc.so
[Channels]
cliprdr=true
drdynvc=true
"""
    session = """[Globals]
ListenAddress=0.0.0.0
[Security]
AllowRootLogin=true
[Xorg]
param=/usr/lib/xorg/Xorg
param=-config
param=xrdp/xorg.conf
[Sessions]
Policy=UBDC
"""

    def test_configuration_and_repeated_setup(self):
        main, session = configure("192.168.12.34", self.main, self.session)
        self.assertEqual(configure("192.168.12.34", main, session), (main, session))
        self.assertNotIn("[Xvnc]", main)
        self.assertNotIn("[vnc-any]", main)
        self.assertEqual(main.count("port=tcp://192.168.12.34:3389"), 1)
        self.assertIn("security_layer=tls", main)
        self.assertIn("cliprdr=false", main)
        self.assertIn("allow_channels=false", main)
        self.assertIn("ListenAddress=127.0.0.1", session)
        self.assertIn("AlwaysGroupCheck=true", session)
        self.assertIn("AllowRootLogin=false", session)
        self.assertIn("TerminalServerUsers=lan-desktop-users", session)
        self.assertIn("param=/usr/lib/xorg/Xorg\nparam=-config\nparam=xrdp/xorg.conf", session)

    def test_refuse_unknown_template(self):
        with self.assertRaises(ValueError):
            configure("192.168.12.34", "[Globals]\nport=3389\n", self.session)

    @unittest.skipUnless(shutil.which("openssl"), "OpenSSL CLI required for temporary TLS certificates")
    def test_service_credentials_and_permissions(self):
        verify = host["verify_service_credentials"]
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            cert, key = folder / "test.crt", folder / "test.key"
            subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
                            "-subj", "/CN=localhost", "-keyout", key, "-out", cert],
                           check=True, capture_output=True)

            def run_probe(*args):
                self.assertEqual(args[:5], ("runuser", "-u", "xrdp", "--", "/usr/bin/python3"))
                subprocess.run([sys.executable, *args[5:]], check=True, capture_output=True)

            with patch.dict(verify.__globals__, CONFIG=folder, CERT=cert, KEY=key, run=run_probe), \
                    patch.object(os, "chown", create=True) as chown, \
                    patch.object(Path, "chmod", autospec=True, side_effect=Path.chmod) as chmod:
                verify(983)
                chown.assert_called_once_with(key, 0, 983)
                for file, mode in ((folder, 0o755), (key, 0o640), (cert, 0o644)):
                    chmod.assert_any_call(file, mode)
                subprocess.run(["openssl", "genpkey", "-algorithm", "RSA", "-pkeyopt",
                                "rsa_keygen_bits:2048", "-out", key], check=True, capture_output=True)
                with self.assertRaises(subprocess.CalledProcessError):
                    verify(983)


if __name__ == "__main__":
    unittest.main()
