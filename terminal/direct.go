package main

import (
	"bufio"
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"errors"
	"fmt"
	"net"
	"os"
	"os/signal"
	"strings"
	"sync"
	"time"

	"golang.org/x/crypto/ssh"
	"golang.org/x/term"
)

const directVersion = "SSH-2.0-Thixis-Direct-1"

// A standalone listener has no desktop from which to inherit trust. Ask the
// host once for each new, proven client key. No keys are written to disk.
type directTerminal struct {
	signer   ssh.Signer
	ctx      context.Context
	prompt   func(context.Context, string) bool
	approval chan struct{}
	mu       sync.Mutex
	grants   map[string]bool
}

func newDirectTerminal(ctx context.Context, prompt func(context.Context, string) bool) (*directTerminal, error) {
	_, private, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		return nil, err
	}
	signer, err := ssh.NewSignerFromKey(private)
	if err != nil {
		return nil, err
	}
	return &directTerminal{signer: signer, ctx: ctx, prompt: prompt,
		approval: make(chan struct{}, 1), grants: make(map[string]bool)}, nil
}

func (d *directTerminal) handshakeTimeout() time.Duration { return 70 * time.Second }

func (d *directTerminal) allowed(id string) bool {
	d.mu.Lock()
	defer d.mu.Unlock()
	return d.grants[id]
}

func (d *directTerminal) approve(ctx context.Context, ip string, key ssh.PublicKey) bool {
	id := ip + " " + ssh.FingerprintSHA256(key)
	if d.allowed(id) {
		return true
	}
	// Only the prompt is serialized. Already approved agents can keep working.
	select {
	case d.approval <- struct{}{}:
		defer func() { <-d.approval }()
	case <-ctx.Done():
		return false
	}
	if d.allowed(id) {
		return true
	}
	if ctx.Err() != nil || !d.prompt(ctx, ip) || ctx.Err() != nil {
		return false
	}
	d.mu.Lock()
	defer d.mu.Unlock()
	if len(d.grants) >= 256 {
		return false
	}
	d.grants[id] = true
	return true
}

func (d *directTerminal) accept(raw net.Conn) (*ssh.ServerConn, <-chan ssh.NewChannel, <-chan *ssh.Request, error) {
	ctx, cancel := context.WithTimeout(d.ctx, 65*time.Second)
	defer cancel()
	cfg := &ssh.ServerConfig{
		ServerVersion: directVersion, MaxAuthTries: 1,
		PublicKeyCallback: func(c ssh.ConnMetadata, key ssh.PublicKey) (*ssh.Permissions, error) {
			if c.User() != "terminal" || string(c.ClientVersion()) != directVersion || key.Type() != ssh.KeyAlgoED25519 {
				return nil, errors.New("无效的终端设备身份")
			}
			return nil, nil
		},
		VerifiedPublicKeyCallback: func(c ssh.ConnMetadata, key ssh.PublicKey, _ *ssh.Permissions, _ string) (*ssh.Permissions, error) {
			if !d.approve(ctx, c.RemoteAddr().(*net.TCPAddr).IP.String(), key) {
				return nil, errors.New("终端请求未获允许")
			}
			return nil, nil
		},
	}
	cfg.AddHostKey(d.signer)
	return ssh.NewServerConn(raw, cfg)
}

func runDirectHost(bind string, gui bool) error {
	local := net.ParseIP(bind)
	if bind == "" {
		ip, err := chooseLocal()
		if err != nil {
			return err
		}
		local = ip
	}
	if _, err := lanInterface(local); err != nil {
		return err
	}
	listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: local, Port: terminalPort})
	if err != nil {
		return fmt.Errorf("无法在所选局域网地址开启终端：%w", err)
	}
	defer listener.Close()
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt)
	defer stop()
	type answer struct {
		line string
		at   time.Time
	}
	answers := make(chan answer, 8)
	go func() {
		defer stop()
		s := bufio.NewScanner(os.Stdin)
		for s.Scan() {
			line := strings.ToLower(strings.TrimSpace(s.Text()))
			if line == "q" {
				return
			}
			select {
			case answers <- answer{line, time.Now()}:
			case <-ctx.Done():
				return
			}
		}
	}()
	seq := 0
	auth, err := newDirectTerminal(ctx, func(wait context.Context, ip string) bool {
		seq++
		start := time.Now()
		yes, no := "y", "n"
		if gui {
			yes, no = fmt.Sprintf("y %d", seq), fmt.Sprintf("n %d", seq)
			fmt.Printf("REQUEST\t%d\t%s\n", seq, ip)
			defer fmt.Printf("END\t%d\n", seq)
		} else {
			fmt.Printf("允许 %s 以当前用户运行命令吗？输入 y 并回车允许，直接回车拒绝。\n", ip)
		}
		for {
			select {
			case <-wait.Done():
				return false
			case a := <-answers:
				if a.at.Before(start) {
					continue
				}
				if a.line == yes {
					return true
				}
				if !gui || a.line == no {
					return false
				}
			}
		}
	})
	if err != nil {
		return err
	}
	fmt.Printf("终端已开启　%s\n", local)
	fmt.Println("仅允许可信设备。结束共享可撤销全部终端授权。")
	return listenForTerminals(ctx, listener, auth, func(ip net.IP) bool {
		return directPeer(local, ip)
	}, runPTY)
}

// An interactive window has one SSH connection. An Agent window uses its
// own ephemeral client key and pins the first host key for all later calls.
func directConfig(seed []byte, pin *string) (*ssh.ClientConfig, error) {
	if len(seed) != ed25519.SeedSize {
		return nil, errors.New("终端身份无效")
	}
	signer, err := ssh.NewSignerFromKey(ed25519.NewKeyFromSeed(seed))
	if err != nil {
		return nil, err
	}
	return &ssh.ClientConfig{
		User: "terminal", ClientVersion: directVersion, Auth: []ssh.AuthMethod{ssh.PublicKeys(signer)},
		HostKeyAlgorithms: []string{ssh.KeyAlgoED25519},
		HostKeyCallback: func(_ string, _ net.Addr, key ssh.PublicKey) error {
			fingerprint := ssh.FingerprintSHA256(key)
			if *pin != "" && *pin != fingerprint {
				return errors.New("被控端身份已更换，请重新连接终端")
			}
			*pin = fingerprint
			return nil
		},
	}, nil
}

func runDirectClient(address string, gui bool) error {
	if gui {
		if err := openClientConsole(); err != nil {
			return err
		}
	}
	fd := int(os.Stdin.Fd())
	if !term.IsTerminal(fd) || !term.IsTerminal(int(os.Stdout.Fd())) {
		return errors.New("请在本机交互终端中打开")
	}
	if address == "" && !gui {
		fmt.Println("请输入被控端局域网 IPv4 地址：")
		line, err := bufio.NewReader(os.Stdin).ReadString('\n')
		if err != nil {
			return err
		}
		address = strings.TrimSpace(line)
	}
	ip := net.ParseIP(address)
	if ip.To4() == nil || !ip.IsPrivate() {
		return errors.New("请输入被控端局域网 IPv4 地址")
	}
	seed := make([]byte, ed25519.SeedSize)
	defer clear(seed)
	if _, err := rand.Read(seed); err != nil {
		return err
	}
	var pin string
	config, err := directConfig(seed, &pin)
	if err != nil {
		return err
	}
	fmt.Printf("正在连接 %s，等待被控端允许…\n", ip)
	return withTerminal(ip, config, nil, false, func(tcp net.Conn, client *ssh.Client) error {
		return interactiveShell(tcp, client, fd)
	})
}
