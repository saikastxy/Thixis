#!/usr/bin/env python3
"""Answer independent-desktop discovery queries on the configured xrdp LAN."""

import ipaddress
import json
from pathlib import Path
import socket
import struct
import time


PORT = 45833
MAGIC = b"LanDesktop\x01"
NONCE_END = len(MAGIC) + 1 + 16
PACKET_SIZE = 128
# Linux uapi/linux/in.h. Some supported Python versions omit this constant.
IP_PKTINFO = getattr(socket, "IP_PKTINFO", 8)
PKTINFO = struct.Struct("=I4s4s")


def discovery_reply(query, name):
    if (len(query) != PACKET_SIZE or not query.startswith(MAGIC + b"I")
            or any(query[NONCE_END:])):
        return None
    if (not name.strip() or name != name.strip()
            or not all(ord(c) <= 0xffff and (c.isalpha() or c.isdecimal() or c in "-_. ") for c in name)
            or len(name.encode("utf-8")) > PACKET_SIZE - NONCE_END):
        name = "Linux"
    return MAGIC + b"L" + query[len(MAGIC) + 1:NONCE_END] + name.encode("utf-8")


def received_on_lan(control, ifindex, broadcast):
    for level, kind, data in control:
        if level == socket.IPPROTO_IP and kind == IP_PKTINFO and len(data) == PKTINFO.size:
            interface, _, destination = PKTINFO.unpack(data)
            return interface == ifindex and destination == broadcast.packed
    return False


def serve(config):
    address = ipaddress.IPv4Address(config["address"])
    network = ipaddress.IPv4Network(config["network"])
    ifindex = socket.if_nametoindex(config["interface"])
    name = socket.gethostname()
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as listener:
        listener.setsockopt(socket.IPPROTO_IP, IP_PKTINFO, 1)
        listener.bind(("", PORT))
        window, replies = time.monotonic(), 0
        while True:
            query, control, flags, peer = listener.recvmsg(PACKET_SIZE, socket.CMSG_SPACE(PKTINFO.size))
            if flags & (socket.MSG_TRUNC | socket.MSG_CTRUNC) or peer[1] < 1024:
                continue
            source = ipaddress.IPv4Address(peer[0])
            if source not in network or source in (address, network.network_address, network.broadcast_address):
                continue
            if not received_on_lan(control, ifindex, network.broadcast_address):
                continue
            reply = discovery_reply(query, name)
            if reply is None:
                continue
            now = time.monotonic()
            if now - window >= 1:
                window, replies = now, 0
            if replies >= 32:
                continue
            replies += 1
            info = PKTINFO.pack(ifindex, address.packed, bytes(4))
            try:
                listener.sendmsg([reply], [(socket.IPPROTO_IP, IP_PKTINFO, info)], socket.MSG_DONTROUTE, peer)
            except OSError:
                # A disconnected peer or removed address must not stop discovery.
                continue


if __name__ == "__main__":
    serve(json.loads(Path("/etc/lan-desktop/network.json").read_text()))
