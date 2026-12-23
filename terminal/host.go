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

const maxTerminalConnections = 8

const terminalHangup = "终端共享已停止或本次桌面授权已结束。"

// Each accepted connection gets its own authentication exchange.
type terminalAcceptor interface {
	accept(net.Conn) (*ssh.ServerConn, <-chan ssh.NewChannel, <-chan *ssh.Request, error)
}

type loginAttempt struct {
	ip       string
	failedAt time.Time // zero until authentication finishes
}

type handshakeLimiter struct {
	mu       sync.Mutex
	attempts map[*loginAttempt]struct{}
	changed  chan struct{}
}

func (l *handshakeLimiter) begin(ip string, now time.Time) *loginAttempt {
	attempt, _ := l.reserve(ip, now)
	return attempt
}

// Several windows can start together on one desktop. Queue only behind
// outstanding checks, never past the original deadline or a failure limit.
func (l *handshakeLimiter) wait(ctx context.Context, ip string, deadline time.Time) *loginAttempt {
	for ctx.Err() == nil && time.Now().Before(deadline) {
		attempt, changed := l.reserve(ip, time.Now())
		if changed == nil {
			return attempt
		}
		select {
		case <-changed:
		case <-ctx.Done():
			return nil
		case <-time.After(time.Until(deadline)):
			return nil
		}
	}
	return nil
}

// Reserve an attempt before reading from the peer, so parallel handshakes
// cannot all spend the last remaining attempt in the same time window.
func (l *handshakeLimiter) reserve(ip string, now time.Time) (*loginAttempt, <-chan struct{}) {
	l.mu.Lock()
	defer l.mu.Unlock()
	var count, failed, totalFailed int
	for attempt := range l.attempts {
		if !attempt.failedAt.IsZero() && now.Sub(attempt.failedAt) >= time.Minute {
			delete(l.attempts, attempt)
			continue
		}
		if !attempt.failedAt.IsZero() {
			totalFailed++
			if attempt.ip == ip {
				failed++
			}
		}
		if attempt.ip == ip {
			count++
		}
	}
	if failed >= 5 || totalFailed >= 30 {
		return nil, nil
	}
	if count >= 5 || len(l.attempts) >= 30 {
		if l.changed == nil {
			l.changed = make(chan struct{})
		}
		return nil, l.changed
	}
	if l.attempts == nil {
		l.attempts = make(map[*loginAttempt]struct{})
	}
	attempt := &loginAttempt{ip: ip}
	l.attempts[attempt] = struct{}{}
	return attempt, nil
}

func (l *handshakeLimiter) finish(attempt *loginAttempt, success bool, now time.Time) {
	l.mu.Lock()
	defer l.mu.Unlock()
	if success {
		delete(l.attempts, attempt)
	} else {
		attempt.failedAt = now
	}
	if l.changed != nil {
		close(l.changed)
		l.changed = nil
	}
}

func runHost(bind string, gui bool, desktopPeer net.IP) error {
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
	return listenForTerminals(ctx, listener, pairing, func(peer net.IP) bool {
		return (desktopPeer == nil || desktopPeer.Equal(peer)) && directPeer(local, peer)
	}, runPTY)
}

func listenForTerminals(ctx context.Context, listener net.Listener, pairing terminalAcceptor,
	onLAN func(net.IP) bool, run terminalRunner) error {
	return terminalService{pairing: pairing, log: os.Stdout}.listen(ctx, listener, onLAN, run)
}

type terminalService struct {
	pairing terminalAcceptor
	shared  *desktopGrants
	log     io.Writer
}

func (s terminalService) listen(ctx context.Context, listener net.Listener, onLAN func(net.IP) bool, run terminalRunner) error {
	ctx, cancel := context.WithCancel(ctx)
	stopListener := context.AfterFunc(ctx, func() { listener.Close() })
	var pending sync.WaitGroup
	defer func() {
		cancel()
		stopListener()
		pending.Wait()
	}()
	timeout := 10 * time.Second
	if custom, ok := s.pairing.(interface{ handshakeTimeout() time.Duration }); ok {
		timeout = custom.handshakeTimeout()
	}
	slots := make(chan struct{}, maxTerminalConnections)
	var limiter handshakeLimiter
	var statusMu sync.Mutex
	active := 0
	report := func(peer net.IP, connected bool) {
		// Serialize count changes with their display, including simultaneous exits.
		statusMu.Lock()
		defer statusMu.Unlock()
		if connected {
			active++
			fmt.Fprintf(s.log, "终端已连接　%s\n", peer)
		} else {
			active--
			fmt.Fprintf(s.log, "终端已断开　%s\n", peer)
		}
		fmt.Fprintf(s.log, "终端连接数　%d\n", active)
	}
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
		case slots <- struct{}{}:
		default:
			raw.Close()
			continue
		}
		pending.Add(1)
		go func() {
			defer pending.Done()
			defer func() { <-slots }()
			defer raw.Close()
			if !onLAN(peer) {
				return
			}
			session, end := context.WithCancel(ctx)
			defer end()
			stopConnection := context.AfterFunc(session, func() { raw.Close() })
			defer stopConnection()
			deadline := time.Now().Add(timeout)
			if err := raw.SetDeadline(deadline); err != nil {
				return
			}
			var attempt *loginAttempt
			if s.shared != nil {
				attempt = limiter.wait(session, peer.String(), deadline)
			} else {
				attempt = limiter.begin(peer.String(), time.Now())
			}
			if attempt == nil {
				return
			}
			pairing := s.pairing
			if s.shared != nil {
				grant := s.shared.selectGrant(raw, peer)
				if grant == nil {
					limiter.finish(attempt, false, time.Now())
					return
				}
				pairing = grant
				// Removing this grant interrupts its handshakes, PTYs and
				// commands without affecting any other desktop on this IP.
				unlink := context.AfterFunc(grant.ctx, end)
				defer unlink()
			}
			conn, channels, requests, err := pairing.accept(raw)
			limiter.finish(attempt, err == nil, time.Now())
			if err != nil {
				return
			}
			defer conn.Close()
			// Handshakes are aborted immediately. Once authenticated, the
			// session owns shutdown so it can report a hangup before TCP EOF.
			if !stopConnection() || session.Err() != nil || !onLAN(peer) || raw.SetDeadline(time.Time{}) != nil {
				return
			}
			report(peer, true)
			defer report(peer, false)
			s.serveConnected(session, conn, channels, requests, func() bool { return onLAN(peer) }, run)
		}()
	}
}

func (s terminalService) serveConnected(ctx context.Context, conn ssh.Conn, channels <-chan ssh.NewChannel, requests <-chan *ssh.Request,
	onLAN func() bool, run terminalRunner) {
	closed := make(chan struct{})
	go func() {
		conn.Wait()
		close(closed)
	}()
	active, cancel := context.WithCancel(ctx)
	defer cancel()
	go func() {
		defer cancel()
		ticker := time.NewTicker(3 * time.Second)
		defer ticker.Stop()
		for {
			select {
			case <-closed:
				return
			case <-active.Done():
				// Stop the job immediately. Only the final SSH notification
				// gets a grace period, bounded by the launcher's 2 s timeout.
				select {
				case <-closed:
				case <-time.After(1500 * time.Millisecond):
					conn.Close()
				}
				return
			case <-ticker.C:
				if !onLAN() {
					conn.Close()
					return
				}
			}
		}
	}()
	if err := serveTerminal(channels, requests, active.Done(), run); err != nil {
		fmt.Fprintln(s.log, err)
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
			case "exec":
				// The authenticated connection may open one command OR one PTY.
				var request struct{ Command string }
				if size.cols != 0 || len(req.Payload) > 32772 || ssh.Unmarshal(req.Payload, &request) != nil || !validCommand(request.Command) {
					req.Reply(false, nil)
					continue
				}
				if err := req.Reply(true, nil); err != nil {
					return err
				}
				return serveCommand(channel, requests, gone, request.Command)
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
				changes, disconnected := terminalChanges(requests, gone)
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

func terminalChanges(requests <-chan *ssh.Request, gone <-chan struct{}) (<-chan terminalSize, <-chan struct{}) {
	changes := make(chan terminalSize, 1)
	disconnected := make(chan struct{})
	go func() {
		defer close(disconnected)
		for {
			var req *ssh.Request
			select {
			case <-gone:
				return
			case req = <-requests:
				if req == nil {
					return
				}
			}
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
	select {
	case <-disconnected:
		// RFC 4254 §6.10. A revoked shell was interrupted, not a
		// successful exit. Agent commands retain their own nonzero status.
		signal := struct {
			Signal     string
			CoreDumped bool
			Error      string
			Language   string
		}{string(ssh.SIGHUP), false, terminalHangup, "zh-CN"}
		_, sendErr := channel.SendRequest("exit-signal", false, ssh.Marshal(signal))
		return sendErr
	default:
	}
	if err != nil && code == 0 {
		code = 1
	}
	if err != nil {
		fmt.Fprintln(channel.Stderr(), "被控端的交互终端已停止，请查看被控端窗口。")
	}
	channel.SendRequest("exit-status", false, ssh.Marshal(struct{ Status uint32 }{code}))
	return err
}
