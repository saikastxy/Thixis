package main

import (
	"errors"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"syscall"
	"time"

	"github.com/creack/pty"
	"golang.org/x/crypto/ssh"
	"golang.org/x/sys/unix"
)

func macSize(size terminalSize) *pty.Winsize {
	return &pty.Winsize{Cols: size.cols, Rows: size.rows}
}

// The PTY package returns a blocking descriptor. Wrap a nonblocking
// duplicate so closing the Go file can interrupt outstanding reads/writes.
func pollablePTY(master *os.File) (*os.File, error) {
	fd, err := unix.FcntlInt(master.Fd(), unix.F_DUPFD_CLOEXEC, 0)
	if err != nil {
		return nil, err
	}
	if err := unix.SetNonblock(fd, true); err != nil {
		unix.Close(fd)
		return nil, err
	}
	return os.NewFile(uintptr(fd), "remote terminal"), nil
}

func runPTY(channel ssh.Channel, size terminalSize, resizes <-chan terminalSize, done <-chan struct{}) (uint32, error) {
	shell := os.Getenv("SHELL")
	if !filepath.IsAbs(shell) {
		shell = "/bin/zsh"
	}
	cmd := exec.Command(shell, "-il")
	home, err := os.UserHomeDir()
	if err != nil {
		return 1, err
	}
	cmd.Dir = home
	cmd.Env = append(cmd.Environ(), "TERM=xterm-256color")
	master, err := pty.StartWithSize(cmd, macSize(size))
	if err != nil {
		return 1, err
	}
	terminal, err := pollablePTY(master)
	master.Close()
	if err != nil {
		cmd.Process.Kill()
		cmd.Wait()
		return 1, err
	}
	defer terminal.Close()
	go func() {
		if _, err := io.Copy(terminal, channel); err == nil {
			// An SSH EOF is a half-close; let a shell in canonical mode
			// consume EOF and still return its remaining output.
			terminal.Write([]byte{4})
		}
	}()
	outputDone := make(chan struct{})
	go func() {
		io.Copy(channel, terminal)
		close(outputDone)
	}()
	exited := make(chan error, 1)
	go func() { exited <- cmd.Wait() }()
	for {
		select {
		case waitErr := <-exited:
			select {
			case <-outputDone:
			case <-done:
			case <-time.After(3 * time.Second):
			}
			if waitErr == nil {
				return 0, nil
			}
			var exit *exec.ExitError
			if errors.As(waitErr, &exit) {
				status := exit.Sys().(syscall.WaitStatus)
				if status.Signaled() {
					return uint32(128 + status.Signal()), nil
				}
				return uint32(exit.ExitCode()), nil
			}
			return 1, waitErr
		case next, ok := <-resizes:
			if !ok {
				resizes = nil
				continue
			}
			// A late resize can arrive after the shell has exited.
			// Its exit status is still the authoritative result.
			_ = pty.Setsize(terminal, macSize(next))
		case <-done:
			// Job-control shells can put the foreground program in its
			// own process group. End it as well as the login shell, then
			// close the controlling terminal to deliver the normal hangup.
			group, err := unix.IoctlGetInt(int(terminal.Fd()), unix.TIOCGPGRP)
			if err == nil && group > 0 {
				unix.Kill(-group, unix.SIGHUP)
			}
			cmd.Process.Signal(unix.SIGHUP)
			terminal.Close()
			select {
			case <-exited:
			case <-time.After(time.Second):
				if err == nil && group > 0 {
					// The old foreground process may have exited during
					// the grace period. Only signal this login session.
					if sessionID, e := unix.Getsid(group); e == nil && sessionID == cmd.Process.Pid {
						unix.Kill(-group, unix.SIGKILL)
					}
				}
				cmd.Process.Kill()
				<-exited
			}
			return 1, errors.New("终端连接已关闭")
		}
	}
}
