package main

import (
	"bytes"
	"strings"
	"testing"

	"golang.org/x/crypto/ssh"
)

func TestPairedAgentCommand(t *testing.T) {
	address, _ := testHost(t, runPTY)
	client, err := testConnect(t, address, fixtureCode)
	if err != nil {
		t.Fatal(err)
	}
	session, err := client.NewSession()
	if err != nil {
		t.Fatal(err)
	}
	defer session.Close()
	var out, diagnostic bytes.Buffer
	session.Stdout, session.Stderr = &out, &diagnostic
	err = session.Run("Write-Output '测试'; [Console]::Error.WriteLine('reason'); exit 7")
	exit, ok := err.(*ssh.ExitError)
	if !ok || exit.ExitStatus() != 7 || strings.TrimSpace(out.String()) != "测试" || strings.TrimSpace(diagnostic.String()) != "reason" {
		t.Fatalf("exit=%v stdout=%q stderr=%q", err, out.String(), diagnostic.String())
	}
}
