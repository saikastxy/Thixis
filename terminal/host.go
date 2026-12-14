package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"os/signal"
	"sync"
	"time"

	"golang.org/x/crypto/ssh"
	"golang.org/x/term"
)

type terminalSize struct{ cols, rows uint16 }

type terminalRunner func(ssh.Channel, terminalSize, <-chan terminalSize, <-chan struct{}) (uint32, error)

type failedLogin struct {
	ip string
	at time.Time
}

func allowHandshake(recent *[]failedLogin, ip string, now time.Time) bool {
	entries := *recent
	for len(entries) > 0 && now.Sub(entries[0].at) >= time.Minute {
		entries = entries[1:]
	}
	*recent = entries
	count := 0
	for _, failure := range entries {
		if failure.ip == ip {
			count++
		}
	}
	return count < 5 && len(entries) < 30
}

func runHost(bind string, gui bool) error {
	var local net.IP
	var err error
	if bind == "" {
		local, err = chooseLocal()
		if err != nil {
			return err
		}
	} else {
		local = net.ParseIP(bind)
	}
	if _, err := lanInterface(local); err != nil {
		return err
	}
	var code []byte
	if gui {
		code, err = readGUISecret(os.Stdin)
	} else {
		fmt.Println("设置本机终端配对码（8 至 64 个字符，输入时隐藏），按 Enter 开启终端：")
		code, err = term.ReadPassword(int(os.Stdin.Fd()))
		fmt.Println()
	}
	if err != nil {
		return err
	}
	pairing, err := newTerminalPairing(code)
	clear(code)
	if err != nil {
		return err
	}
	listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: local, Port: terminalPort})
	if err != nil {
		return fmt.Errorf("无法在所选局域网地址开启终端：%w", err)
	}
	defer listener.Close()
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt)
	defer stop()
	go func() {
		io.Copy(io.Discard, os.Stdin) // Closing the Host window also closes this pipe.
		stop()
	}()
	fmt.Printf("终端已开启　%s\n", local)
	fmt.Println("控制端输入此地址和相同配对码即可连接。关闭此窗口或按 Ctrl+C 可结束共享。")
	return listenForTerminals(ctx, listener, pairing, func(peer net.IP) bool { return directPeer(local, peer) }, runPTY)
}

func listenForTerminals(ctx context.Context, listener net.Listener, pairing *terminalPairing,
	onLAN func(net.IP) bool, run terminalRunner) error {
	ctx, cancel := context.WithCancel(ctx)
	stopListener := context.AfterFunc(ctx, func() { listener.Close() })
	var pending sync.WaitGroup
	defer func() {
		cancel()
		stopListener()
		pending.Wait()
	}()
	slot := make(chan struct{}, 1)
	var failures []failedLogin
	for {
		raw, err := listener.Accept()
		if err != nil {
			if ctx.Err() != nil {
				return nil
			}
			return err
		}
		peer := raw.RemoteAddr().(*net.TCPAddr).IP
		select {
		case slot <- struct{}{}:
		default:
			raw.Close()
			continue
		}
		pending.Add(1)
		go func() {
			defer pending.Done()
			defer func() { <-slot }()
			defer raw.Close()
			if !onLAN(peer) || !allowHandshake(&failures, peer.String(), time.Now()) {
				return
			}
			stopConnection := context.AfterFunc(ctx, func() { raw.Close() })
			defer stopConnection()
			if err := raw.SetDeadline(time.Now().Add(10 * time.Second)); err != nil {
				return
			}
			conn, channels, requests, err := pairing.accept(raw)
			if err != nil {
				failures = append(failures, failedLogin{peer.String(), time.Now()})
				return
			}
			defer conn.Close()
			if ctx.Err() != nil || !onLAN(peer) || raw.SetDeadline(time.Time{}) != nil {
				return
			}
			fmt.Printf("终端已连接　%s\n", peer)
			serveConnected(conn, channels, requests, func() bool { return onLAN(peer) }, run)
			fmt.Println("等待终端连接。")
		}()
	}
}

func serveConnected(conn ssh.Conn, channels <-chan ssh.NewChannel, requests <-chan *ssh.Request,
	onLAN func() bool, run terminalRunner) {
	gone := make(chan struct{})
	go func() {
		conn.Wait()
		close(gone)
	}()
	go func() {
		ticker := time.NewTicker(3 * time.Second)
		defer ticker.Stop()
		for {
			select {
			case <-gone:
				return
			case <-ticker.C:
				if !onLAN() {
					conn.Close()
					return
				}
			}
		}
	}()
	if err := serveTerminal(channels, requests, gone, run); err != nil {
		fmt.Println(err)
	}
}

func serveTerminal(channels <-chan ssh.NewChannel, requests <-chan *ssh.Request, gone <-chan struct{},
	run terminalRunner) error {
	go ssh.DiscardRequests(requests)
	setupTimeout := time.NewTimer(15 * time.Second)
	defer setupTimeout.Stop()
	for {
		select {
		case <-setupTimeout.C:
			return errors.New("等待控制端打开终端超时")
		case <-gone:
			return errors.New("控制端已断开")
		case next, open := <-channels:
			if !open {
				return errors.New("控制端已断开")
			}
			if next.ChannelType() != "session" || len(next.ExtraData()) != 0 {
				next.Reject(ssh.UnknownChannelType, "interactive session required")
				continue
			}
			channel, sessionRequests, err := next.Accept()
			if err != nil {
				return err
			}
			defer channel.Close()
			go func() {
				for extra := range channels {
					extra.Reject(ssh.Prohibited, "one terminal per connection")
				}
			}()
			return handleTerminal(channel, sessionRequests, gone, setupTimeout.C, run)
		}
	}
}

func dimensions(cols, rows uint32) (terminalSize, bool) {
	if cols < 1 || cols > 4096 || rows < 1 || rows > 4096 {
		return terminalSize{}, false
	}
	return terminalSize{uint16(cols), uint16(rows)}, true
}

func readPTYRequest(payload []byte) (terminalSize, bool) {
	var pty struct {
		Term                                string
		Cols, Rows, PixelWidth, PixelHeight uint32
		Modes                               string
	}
	if len(payload) > 2048 || ssh.Unmarshal(payload, &pty) != nil || len(pty.Term) > 128 {
		return terminalSize{}, false
	}
	return dimensions(pty.Cols, pty.Rows)
}

func readResize(payload []byte) (terminalSize, bool) {
	var size struct{ Cols, Rows, PixelWidth, PixelHeight uint32 }
	if ssh.Unmarshal(payload, &size) != nil {
		return terminalSize{}, false
	}
	return dimensions(size.Cols, size.Rows)
}

func handleTerminal(channel ssh.Channel, requests <-chan *ssh.Request, gone <-chan struct{},
	setupTimeout <-chan time.Time, run terminalRunner) error {
	var size terminalSize
	for {
		select {
		case <-setupTimeout:
			return errors.New("等待交互终端请求超时")
		case <-gone:
			return errors.New("控制端已断开")
		case req, open := <-requests:
			if !open {
				return errors.New("控制端已关闭终端")
			}
			switch req.Type {
			case "pty-req":
				next, valid := readPTYRequest(req.Payload)
				accept := valid && size.cols == 0
				if accept {
					size = next
				}
				req.Reply(accept, nil)
			case "shell":
				if size.cols == 0 || len(req.Payload) != 0 {
					req.Reply(false, nil)
					continue
				}
				changes, disconnected := terminalChanges(requests)
				if err := req.Reply(true, nil); err != nil {
					return err
				}
				return startTerminal(channel, changes, disconnected, size, run)
			default:
				req.Reply(false, nil)
			}
		}
	}
}

func terminalChanges(requests <-chan *ssh.Request) (<-chan terminalSize, <-chan struct{}) {
	changes := make(chan terminalSize, 1)
	disconnected := make(chan struct{})
	go func() {
		defer close(disconnected)
		for req := range requests {
			next, valid := readResize(req.Payload)
			accept := req.Type == "window-change" && valid
			if accept {
				// Drop a stale resize when the consumer is busy.
				select {
				case <-changes:
				default:
				}
				changes <- next
			}
			req.Reply(accept, nil)
		}
	}()
	return changes, disconnected
}

func startTerminal(channel ssh.Channel, changes <-chan terminalSize, disconnected <-chan struct{}, size terminalSize, run terminalRunner) error {
	code, err := run(channel, size, changes, disconnected)
	if err != nil && code == 0 {
		code = 1
	}
	if err != nil {
		fmt.Fprintln(channel.Stderr(), "被控端的交互终端已停止，请查看被控端窗口。")
	}
	channel.SendRequest("exit-status", false, ssh.Marshal(struct{ Status uint32 }{code}))
	return err
}
