package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"strings"
	"time"
	"unicode/utf8"

	"golang.org/x/crypto/ssh"
)

func validCommand(s string) bool {
	return len(s) <= 32768 && utf8.ValidString(s) && strings.TrimSpace(s) != "" && !strings.ContainsRune(s, 0)
}

// One private stdin message from Controller. Neither the code nor the command
// appears in the helper's arguments. The user-facing terminal retains its PTY.
func runAgentClient(address string, attached bool) error {
	var request struct {
		Code, Command, HostPin string
		Identity               []byte
	}
	if json.NewDecoder(io.LimitReader(os.Stdin, 65536)).Decode(&request) != nil || !validCommand(request.Command) {
		return errors.New("未收到有效的终端任务")
	}
	secret := []byte(request.Code)
	request.Code = ""
	defer clear(secret)
	var ip net.IP
	var config *ssh.ClientConfig
	var err error
	first := request.Identity != nil && request.HostPin == ""
	if request.Identity != nil {
		defer clear(request.Identity)
		ip = net.ParseIP(address)
		if attached || ip.To4() == nil || !ip.IsPrivate() || len(secret) != 0 || first && request.Command != "hostname" {
			return errors.New("无效的终端授权请求")
		}
		config, err = directConfig(request.Identity, &request.HostPin)
	} else {
		if err := validatePairingCode(secret); err != nil {
			return err
		}
		ip, config, err = terminalTarget(address, secret, false)
	}
	if err != nil {
		return err
	}
	return withTerminal(ip, config, secret, attached, func(tcp net.Conn, client *ssh.Client) error {
		if first {
			fmt.Fprintln(os.Stdout, request.HostPin)
		}
		session, err := client.NewSession()
		if err != nil {
			return err
		}
		defer session.Close()
		session.Stdout, session.Stderr = os.Stdout, os.Stderr
		if err := session.Start(request.Command); err != nil {
			return errors.New("终端不支持 Agent 任务，请更新被控端的 LanTerminal")
		}
		tcp.SetDeadline(time.Time{})
		return session.Wait()
	})
}

func serveCommand(ch ssh.Channel, requests <-chan *ssh.Request, gone <-chan struct{}, command string) error {
	closed := make(chan struct{})
	go func() {
		ssh.DiscardRequests(requests)
		close(closed)
	}()
	status, err := runCommand(ch, command, gone, closed)
	if err != nil {
		fmt.Fprintln(ch.Stderr(), "终端任务失败：", err)
	}
	ch.SendRequest("exit-status", false, ssh.Marshal(struct{ Status uint32 }{status}))
	return err
}

func runCommand(ch ssh.Channel, command string, gone, closed <-chan struct{}) (uint32, error) {
	cmd, err := commandShell(command)
	if err != nil {
		return 1, err
	}
	cmd.Dir, err = os.UserHomeDir()
	if err != nil {
		return 1, err
	}
	cmd.Stdout, cmd.Stderr = ch, ch.Stderr()
	cmd.WaitDelay = 2 * time.Second
	if err := cmd.Start(); err != nil {
		return 1, err
	}
	release, err := containCommand(cmd)
	if err != nil {
		cmd.Process.Kill()
		cmd.Wait()
		return 1, err
	}
	defer release()
	done := make(chan error, 1)
	go func() { done <- cmd.Wait() }()
	select {
	case err := <-done:
		var exit *exec.ExitError
		if errors.As(err, &exit) {
			return uint32(exit.ExitCode()), nil
		}
		if err != nil {
			return 1, err
		}
		return 0, nil
	case <-gone:
	case <-closed:
	}
	// Closing the process group also stops children which inherited the pipes.
	return 1, errors.New("终端连接已关闭")
}
