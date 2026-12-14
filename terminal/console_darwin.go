package main

import (
	"context"
	"errors"
	"net"
	"os/exec"
	"slices"
	"strings"
	"time"
)

func openClientConsole() error { return errors.New("请从 LanTerminal.command 打开本机终端。") }

func lanAdapter(nic net.Interface) bool {
	return strings.HasPrefix(nic.Name, "en") || strings.HasPrefix(nic.Name, "bridge")
}

func onLink(nic adapter, peer net.IP) bool {
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, "/sbin/route", "-n", "get", "-inet", peer.String())
	cmd.Env = []string{"LC_ALL=C"}
	data, err := cmd.Output()
	if err != nil {
		return false
	}
	var iface, flags string
	for _, line := range strings.Split(string(data), "\n") {
		k, v, ok := strings.Cut(strings.TrimSpace(line), ":")
		if !ok {
			continue
		}
		switch k {
		case "interface":
			iface = strings.TrimSpace(v)
		case "flags":
			flags = strings.Trim(strings.TrimSpace(v), "<>")
		}
	}
	f := strings.Split(flags, ",")
	return iface == nic.Name && slices.Contains(f, "UP") && !slices.Contains(f, "GATEWAY") &&
		!slices.Contains(f, "REJECT") && !slices.Contains(f, "BLACKHOLE")
}

func enableOutput() (func(), error) { return func() {}, nil }

// Terminal.app displays stderr from the Finder launcher.
func showClientError(message string) {}
