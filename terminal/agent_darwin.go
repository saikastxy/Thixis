package main

import (
	"os"
	"os/exec"
	"path/filepath"
	"syscall"
)

func commandShell(command string) (*exec.Cmd, error) {
	shell := os.Getenv("SHELL")
	if !filepath.IsAbs(shell) {
		shell = "/bin/zsh"
	}
	cmd := exec.Command(shell, "-c", command)
	cmd.SysProcAttr = &syscall.SysProcAttr{Setpgid: true}
	return cmd, nil
}

func containCommand(cmd *exec.Cmd) (func(), error) {
	return func() { syscall.Kill(-cmd.Process.Pid, syscall.SIGKILL) }, nil
}
