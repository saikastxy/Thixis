package main

import (
	"encoding/binary"
	"errors"
	"net"
	"os"
	"unsafe"

	"golang.org/x/sys/windows"
)

var bestRoute = windows.NewLazySystemDLL("iphlpapi.dll").NewProc("GetBestRoute")

// The GUI starts the helper with a private input pipe and no console. After
// reading the credential, attach the interactive shell to its own console.
func openClientConsole() error {
	alloc := windows.NewLazySystemDLL("kernel32.dll").NewProc("AllocConsole")
	if ok, _, err := alloc.Call(); ok == 0 && !errors.Is(err, windows.ERROR_ACCESS_DENIED) {
		return err
	}
	input, err := os.OpenFile("CONIN$", os.O_RDWR, 0)
	if err != nil {
		return err
	}
	output, err := os.OpenFile("CONOUT$", os.O_RDWR, 0)
	if err != nil {
		input.Close()
		return err
	}
	os.Stdin.Close()
	os.Stdin, os.Stdout, os.Stderr = input, output, output
	return nil
}

func lanAdapter(nic net.Interface) bool {
	row := windows.MibIfRow{Index: uint32(nic.Index)}
	return windows.GetIfEntry(&row) == nil && (row.Type == windows.IF_TYPE_ETHERNET_CSMACD || row.Type == windows.IF_TYPE_IEEE80211)
}

func onLink(nic adapter, peer net.IP) bool {
	// MIB_IPFORWARDROW, in SDK field order.
	var row struct {
		Destination, Mask, Policy, NextHop, InterfaceIndex, Type uint32
		Other                                                    [8]uint32
	}
	src := binary.LittleEndian.Uint32(nic.network.IP.To4())
	rc, _, _ := bestRoute.Call(uintptr(binary.LittleEndian.Uint32(peer.To4())), uintptr(src), uintptr(unsafe.Pointer(&row)))
	return rc == 0 && row.Type == 3 && row.InterfaceIndex == uint32(nic.Index) && (row.NextHop == 0 || row.NextHop == src)
}

func enableOutput() (func(), error) {
	h := windows.Handle(os.Stdout.Fd())
	var mode uint32
	if err := windows.GetConsoleMode(h, &mode); err != nil {
		return nil, err
	}
	err := windows.SetConsoleMode(h, mode|windows.ENABLE_PROCESSED_OUTPUT|windows.ENABLE_VIRTUAL_TERMINAL_PROCESSING)
	return func() { windows.SetConsoleMode(h, mode) }, err
}

func showClientError(message string) {
	title, _ := windows.UTF16PtrFromString("远程终端")
	body, err := windows.UTF16PtrFromString(message)
	if err == nil {
		windows.MessageBox(0, body, title, windows.MB_OK|windows.MB_ICONERROR)
	}
}
