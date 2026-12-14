package main

import (
	"bufio"
	"encoding/binary"
	"errors"
	"fmt"
	"net"
	"os"
	"strconv"
	"strings"
)

type adapter struct {
	net.Interface
	network *net.IPNet // IP is the assigned address, used to bind each connection.
}

func usableHost(n *net.IPNet, ip net.IP) bool {
	v := ip.To4()
	mask := n.Mask
	if v == nil || len(mask) != 4 || !ip.IsPrivate() || !n.Contains(ip) {
		return false
	}
	host := binary.BigEndian.Uint32(v) &^ binary.BigEndian.Uint32(mask)
	return host != 0 && host != ^binary.BigEndian.Uint32(mask)
}

func localAdapters() ([]adapter, error) {
	interfaces, err := net.Interfaces()
	if err != nil {
		return nil, err
	}
	var list []adapter
	for _, nic := range interfaces {
		if nic.Flags&(net.FlagUp|net.FlagBroadcast) != net.FlagUp|net.FlagBroadcast ||
			nic.Flags&(net.FlagLoopback|net.FlagPointToPoint) != 0 || !lanAdapter(nic) {
			continue
		}
		addrs, err := nic.Addrs()
		if err != nil {
			continue
		}
		for _, addr := range addrs {
			n, ok := addr.(*net.IPNet)
			if !ok || !usableHost(n, n.IP) {
				continue
			}
			ones, bits := n.Mask.Size()
			if bits != 32 || ones > 30 || !n.IP.Mask(n.Mask).IsPrivate() {
				continue
			}
			broadcast := binary.BigEndian.Uint32(n.IP.To4()) | ^binary.BigEndian.Uint32(n.Mask)
			var last [4]byte
			binary.BigEndian.PutUint32(last[:], broadcast)
			if net.IP(last[:]).IsPrivate() {
				list = append(list, adapter{nic, n})
			}
		}
	}
	return list, nil
}

func lanInterface(ip net.IP) (*net.IPNet, error) {
	list, err := localAdapters()
	if err != nil {
		return nil, err
	}
	for _, nic := range list {
		if nic.network.IP.Equal(ip) {
			return nic.network, nil
		}
	}
	return nil, errors.New("所选地址不是本机可用的局域网 IPv4 地址。")
}

// Use the kernel's selected route as well as the interface mask. A more
// specific route through a gateway must not turn a LAN invitation into WAN access.
func peerAdapter(local, peer net.IP) (*adapter, error) {
	list, err := localAdapters()
	if err != nil {
		return nil, err
	}
	own, err := net.InterfaceAddrs()
	if err != nil {
		return nil, err
	}
	for _, a := range own {
		if n, ok := a.(*net.IPNet); ok && n.IP.Equal(peer) {
			return nil, errors.New("请输入另一台局域网电脑的地址。")
		}
	}
	for _, nic := range list {
		if (local == nil || nic.network.IP.Equal(local)) && usableHost(nic.network, peer) && onLink(nic, peer) {
			return &nic, nil
		}
	}
	return nil, errors.New("对方不在所选网卡的直连私有网段内。")
}

func directPeer(local, remote net.IP) bool {
	_, err := peerAdapter(local, remote)
	return err == nil
}

func chooseLocal() (net.IP, error) {
	list, err := localAdapters()
	if err != nil {
		return nil, err
	}
	if len(list) == 0 {
		return nil, errors.New("没有可用的局域网 IPv4 网卡。")
	}
	if len(list) == 1 {
		return list[0].network.IP, nil
	}
	fmt.Println("请选择与控制端相连的网卡：")
	for i, nic := range list {
		fmt.Printf("%d. %s  %s\n", i+1, nic.Name, nic.network.IP)
	}
	line, err := bufio.NewReader(os.Stdin).ReadString('\n')
	if err != nil {
		return nil, err
	}
	i, err := strconv.Atoi(strings.TrimSpace(line))
	if err != nil || i < 1 || i > len(list) {
		return nil, errors.New("网卡编号无效。")
	}
	return list[i-1].network.IP, nil
}
