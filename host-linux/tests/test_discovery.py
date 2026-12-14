import ipaddress
from pathlib import Path
import runpy
import socket
import unittest


discovery = runpy.run_path(str(Path(__file__).resolve().parents[1] / "discover.py"))
reply = discovery["discovery_reply"]
nonce = bytes(range(16))
query = b"LanDesktop\x01I" + nonce + bytes(100)


class DiscoveryTests(unittest.TestCase):
    def test_windows_query_linux_reply(self):
        self.assertEqual(reply(query, "desk-vm"), b"LanDesktop\x01L" + nonce + b"desk-vm")
        for invalid in (query[:-1], query + bytes(1), query[:-1] + b"X",
                        query.replace(b"I", b"Q"), bytes(128)):
            self.assertIsNone(reply(invalid, "desk-vm"))

    def test_unusable_hostname(self):
        for name in ("", "invalid/name", "机" * 40, "bad\nname", "🙂", "bad\udcff"):
            with self.subTest(name=name):
                self.assertEqual(reply(query, name), b"LanDesktop\x01L" + nonce + b"Linux")

    def test_interface_and_broadcast(self):
        broadcast = ipaddress.IPv4Address("192.168.1.255")
        check = discovery["received_on_lan"]
        def control(index, destination):
            payload = discovery["PKTINFO"].pack(index, bytes(4), socket.inet_aton(destination))
            return [(socket.IPPROTO_IP, discovery["IP_PKTINFO"], payload)]
        self.assertTrue(check(control(4, "192.168.1.255"), 4, broadcast))
        self.assertFalse(check(control(5, "192.168.1.255"), 4, broadcast))
        self.assertFalse(check(control(4, "192.168.1.1"), 4, broadcast))
        self.assertFalse(check([], 4, broadcast))
