package main

import (
	"bufio"
	"errors"
	"fmt"
	"net"
	"os"
	"strconv"
	"strings"
	"time"

	"golang.org/x/crypto/ssh"
	"golang.org/x/term"
)

func windowSize() (int, int) {
	w, h, err := term.GetSize(int(os.Stdout.Fd()))
	if err != nil || w < 1 || h < 1 {
		return 80, 24
	}
	return min(w, 1000), min(h, 1000)
}

func terminalClientConfig(key ssh.PublicKey, credential string) *ssh.ClientConfig {
	return &ssh.ClientConfig{
		User: "terminal", Auth: []ssh.AuthMethod{ssh.Password(credential)},
		HostKeyCallback: ssh.FixedHostKey(key), HostKeyAlgorithms: []string{ssh.KeyAlgoED25519},
	}
}

func terminalTarget(address string, secret []byte, promptAddress bool) (net.IP, *ssh.ClientConfig, error) {
	if invite, err := parseInvite(string(secret)); err == nil {
		if address != "" && !net.ParseIP(address).Equal(invite.ip) {
			return nil, nil, errors.New("邀请中的地址与所选被控端不一致，请核对设备。")
		}
		return invite.ip, terminalClientConfig(invite.key, invite.password), nil
	}
	if err := validatePairingCode(secret); err != nil {
		return nil, nil, err
	}
	if address == "" && promptAddress {
		fmt.Println("请输入被控端显示的局域网 IPv4 地址：")
		line, err := bufio.NewReader(os.Stdin).ReadString('\n')
		if err != nil {
			return nil, nil, err
		}
		address = strings.TrimSpace(line)
	}
	ip := net.ParseIP(address)
	if ip.To4() == nil || !ip.IsPrivate() {
		return nil, nil, errors.New("请输入被控端的局域网 IPv4 地址。")
	}
	return ip, nil, nil
}

func runClient(address string, gui, attached bool) error {
	var secret []byte
	var err error
	if gui {
		secret, err = readGUISecret(os.Stdin)
		if err != nil {
			return err
		}
		defer clear(secret)
		if err := openClientConsole(); err != nil {
			return err
		}
	}
	fd := int(os.Stdin.Fd())
	if !term.IsTerminal(fd) || !term.IsTerminal(int(os.Stdout.Fd())) {
		return errors.New("请在本机的交互终端窗口打开此功能。")
	}
	if !gui {
		fmt.Println("输入或粘贴被控端设置的终端配对码，按 Enter（输入时隐藏，也支持旧版完整邀请）：")
		secret, err = term.ReadPassword(fd)
		fmt.Println()
		if err != nil {
			return err
		}
		defer clear(secret)
	}
	ip, config, err := terminalTarget(address, secret, !gui)
	if err != nil {
		return err
	}
	fmt.Printf("正在连接 %s…\n", ip)
	if config != nil {
		fmt.Println("正在使用旧版邀请，请在被控端确认终端请求。")
	}
	return withTerminal(ip, config, secret, attached, func(tcp net.Conn, client *ssh.Client) error {
		return interactiveShell(tcp, client, fd)
	})
}

func withTerminal(ip net.IP, config *ssh.ClientConfig, secret []byte, attached bool, use func(net.Conn, *ssh.Client) error) error {
	nic, err := peerAdapter(nil, ip)
	if err != nil {
		return err
	}

	target := net.JoinHostPort(ip.String(), strconv.Itoa(terminalPort))
	dialer := net.Dialer{Timeout: 8 * time.Second, LocalAddr: &net.TCPAddr{IP: nic.network.IP}}
	tcp, err := dialer.Dial("tcp4", target)
	if err != nil {
		return fmt.Errorf("连接失败，请确认被控端已开启终端，且防火墙允许局域网访问：%w", err)
	}
	defer tcp.Close()
	timeout := 12 * time.Second
	direct := config != nil && config.ClientVersion == directVersion
	if direct {
		timeout = 75 * time.Second
	}
	tcp.SetDeadline(time.Now().Add(timeout))
	if attached {
		config, err = attachedClientConfig(tcp, secret)
		if err != nil {
			return errors.New("无法连接桌面关联终端。请检查授权是否有效、终端是否已满，并确认两端程序都已更新。")
		}
	} else if config == nil {
		config, err = pairedClientConfig(tcp, secret)
		if err != nil {
			return fmt.Errorf("无法完成终端配对，请确认两端版本和授权方式一致：%w", err)
		}
	}
	clear(secret)
	conn, channels, requests, err := ssh.NewClientConn(tcp, target, config)
	if err != nil {
		if direct {
			return fmt.Errorf("连接未获允许，请检查被控端是否已开启新版独立终端或连接已满：%w", err)
		}
		return fmt.Errorf("终端身份验证失败：%w", err)
	}
	if direct && string(conn.ServerVersion()) != directVersion {
		conn.Close()
		return errors.New("对方未运行新版独立终端")
	}
	client := ssh.NewClient(conn, channels, requests)
	defer client.Close()
	return use(tcp, client)
}

func interactiveShell(tcp net.Conn, client *ssh.Client, fd int) error {
	tcp.SetDeadline(time.Now().Add(75 * time.Second))
	s, err := client.NewSession()
	if err != nil {
		return err
	}
	defer s.Close()
	w, h := windowSize()
	if err = s.RequestPty("xterm-256color", h, w, ssh.TerminalModes{}); err != nil {
		return err
	}
	restoreOut, err := enableOutput()
	if err != nil {
		return err
	}
	defer restoreOut()
	state, err := term.MakeRaw(fd)
	if err != nil {
		return err
	}
	defer term.Restore(fd, state)
	s.Stdin, s.Stdout, s.Stderr = os.Stdin, os.Stdout, os.Stderr
	if err = s.Shell(); err != nil {
		return fmt.Errorf("终端请求被拒绝、已超时或被控端已关闭：%w", err)
	}
	tcp.SetDeadline(time.Time{})
	stop := make(chan struct{})
	defer close(stop)
	go func() {
		ticker := time.NewTicker(250 * time.Millisecond)
		defer ticker.Stop()
		for {
			select {
			case <-stop:
				return
			case <-ticker.C:
				width, height := windowSize()
				if width != w || height != h {
					if s.WindowChange(height, width) != nil {
						return
					}
					w, h = width, height
				}
			}
		}
	}()
	return s.Wait()
}

func run(args []string) error {
	if len(args) == 0 {
		fmt.Println("Thixis · 终端与剪贴板\n1. 开放本机终端（按设备允许）\n2. 连接远程终端\n3. 远程剪贴板：等待另一台电脑连接\n4. 远程剪贴板：连接另一台电脑\n5. 使用旧版终端配对码连接\n输入编号，按 Enter：")
		line, err := bufio.NewReader(os.Stdin).ReadString('\n')
		if err != nil {
			return err
		}
		switch strings.TrimSpace(line) {
		case "1":
			args = []string{"host"}
		case "2":
			args = []string{"connect"}
		case "3":
			args = []string{"clipboard-host"}
		case "4":
			args = []string{"clipboard-connect"}
		case "5":
			args = []string{"connect-code"}
		}
	}
	if len(args) == 3 && args[0] == "clipboard-host-attached" {
		return runAttachedClipboard(true, args[1], args[2])
	}
	if len(args) == 3 && args[0] == "host-attached" {
		peer := net.ParseIP(args[2])
		if peer.To4() == nil || !peer.IsPrivate() {
			return errors.New("无效的桌面控制端地址。")
		}
		return runHost(args[1], true, peer)
	}
	if len(args) >= 1 && len(args) <= 2 {
		address := ""
		if len(args) == 2 {
			address = args[1]
		}
		switch args[0] {
		case "clipboard-connect-attached":
			return runAttachedClipboard(false, address, "")
		case "host-shared":
			return runSharedHost(address)
		case "agent-gui", "agent-attached":
			return runAgentClient(address, args[0] == "agent-attached")
		case "host", "host-direct":
			return runDirectHost(address, args[0] == "host-direct")
		case "connect", "connect-direct":
			return runDirectClient(address, args[0] == "connect-direct")
		case "host-code", "host-gui":
			return runHost(address, args[0] == "host-gui", nil)
		case "connect-code", "connect-window", "connect-gui", "connect-attached":
			attached := args[0] == "connect-attached"
			return runClient(address, args[0] == "connect-gui" || attached, attached)
		case "clipboard-host", "clipboard-host-gui":
			return runClipboard(true, address, args[0] == "clipboard-host-gui")
		case "clipboard-connect", "clipboard-connect-gui":
			return runClipboard(false, address, args[0] == "clipboard-connect-gui")
		}
	}
	return errors.New("请运行 LanTerminal 并选择终端或剪贴板功能。")
}

// A host-initiated hangup ends the interactive window quietly. An unexpected
// EOF still needs a diagnostic, and must never count as a successful command.
func terminalFailure(err error, agent bool) (int, string, bool) {
	var exit *ssh.ExitError
	if errors.As(err, &exit) {
		if agent {
			return exit.ExitStatus(), "", false
		}
		if exit.Signal() == string(ssh.SIGHUP) && exit.Msg() == terminalHangup {
			return exit.ExitStatus(), terminalHangup, false
		}
		return exit.ExitStatus(), fmt.Sprintf("远程终端已退出，退出码 %d。", exit.ExitStatus()), true
	}
	var missing *ssh.ExitMissingError
	if errors.As(err, &missing) {
		return 1, "远程终端连接意外中断，未收到退出状态。请检查网络和被控端的终端授权后重新连接。", true
	}
	return 1, err.Error(), true
}

func main() {
	if err := run(os.Args[1:]); err != nil {
		var mode string
		if len(os.Args) >= 2 {
			mode = os.Args[1]
		}
		status, message, notify := terminalFailure(err, mode == "agent-gui" || mode == "agent-attached")
		if message != "" {
			fmt.Fprintln(os.Stderr, message)
		}
		if notify && (mode == "connect-window" || mode == "connect-gui" || mode == "connect-direct" || mode == "connect-attached") {
			showClientError(message)
		}
		os.Exit(status)
	}
}
