// Command packaging creates the macOS Finder bundle on the Windows build host.
package main

import (
	"archive/zip"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"time"
)

func add(archive *zip.Writer, source, name string, mode os.FileMode) error {
	file, err := os.Open(source)
	if err != nil {
		return err
	}
	defer file.Close()
	header := &zip.FileHeader{Name: "LanTerminal/" + name, Method: zip.Deflate,
		Modified: time.Date(1980, 1, 1, 0, 0, 0, 0, time.UTC)}
	header.SetMode(mode)
	entry, err := archive.CreateHeader(header)
	if err != nil {
		return err
	}
	_, err = io.Copy(entry, file)
	return err
}

func pack(stage, launcher string) (err error) {
	out, err := os.Create(filepath.Join(stage, "LanTerminal-macOS.zip"))
	if err != nil {
		return err
	}
	defer func() {
		if closeErr := out.Close(); err == nil {
			err = closeErr
		}
	}()
	archive := zip.NewWriter(out)
	if err := add(archive, launcher, "LanTerminal.command", 0755); err != nil {
		return err
	}
	for _, binary := range []string{"LanTerminal-amd64", "LanTerminal-arm64"} {
		if err := add(archive, filepath.Join(stage, binary), binary, 0755); err != nil {
			return err
		}
	}
	const notice = "LanTerminal-LICENSES.txt"
	if err := add(archive, filepath.Join(stage, notice), notice, 0644); err != nil {
		return err
	}
	return archive.Close()
}

func main() {
	if len(os.Args) != 3 {
		fmt.Fprintln(os.Stderr, "usage: packaging STAGING_DIRECTORY LAUNCHER")
		os.Exit(2)
	}
	if err := pack(os.Args[1], os.Args[2]); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
