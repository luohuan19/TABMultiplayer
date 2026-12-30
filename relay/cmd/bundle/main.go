// Run from relay/ on either build platform. Only ship the files listed here.
// In particular, never copy a local .env, a NetBird address list or game data.
package main

import (
	"archive/zip"
	"bytes"
	"crypto/sha256"
	"fmt"
	"log"
	"os"
	"os/exec"
	"path/filepath"
)

func build(platform, arch, dest string) error {
	cmd := exec.Command("go", "build", "-trimpath", "-buildvcs=false", "-ldflags=-s -w", "-o", dest, ".")
	cmd.Env = append(os.Environ(), "CGO_ENABLED=0", "GOOS="+platform, "GOARCH="+arch)
	cmd.Stdout, cmd.Stderr = os.Stdout, os.Stderr
	return cmd.Run()
}

func bundle(out string) error {
	for _, dir := range []string{"relay", "server"} {
		if err := os.MkdirAll(filepath.Join(out, dir), 0755); err != nil {
			return err
		}
	}
	if err := build("windows", "amd64", filepath.Join(out, "relay", "tabmp-relay.exe")); err != nil {
		return err
	}
	tmp, err := os.MkdirTemp("", "tabmp-server-")
	if err != nil {
		return err
	}
	defer os.RemoveAll(tmp)
	var buf, sums bytes.Buffer
	z := zip.NewWriter(&buf)
	add := func(name string, data []byte, mode os.FileMode) error {
		// 1980-01-01 is the earliest valid DOS date for unzip tools.
		h := &zip.FileHeader{Name: name, Method: zip.Deflate, ModifiedDate: 33}
		h.SetMode(mode)
		w, err := z.CreateHeader(h)
		if err != nil {
			return err
		}
		_, err = w.Write(data)
		return err
	}
	files := []string{"README.md", "../LICENSE", "Go-LICENSE.txt", "tabmp-relay.service", "tabmp-relay.env.example", "start-sync.sh"}
	textFiles := len(files)
	for _, arch := range []string{"amd64", "arm64"} {
		path := filepath.Join(tmp, "tabmp-relay-linux-"+arch)
		if err := build("linux", arch, path); err != nil {
			return err
		}
		files = append(files, path)
	}
	for i, path := range files {
		data, err := os.ReadFile(path)
		if err != nil {
			return err
		}
		mode := os.FileMode(0755)
		if i < textFiles {
			if path != "start-sync.sh" {
				mode = 0644
			}
			data = bytes.ReplaceAll(data, []byte("\r\n"), []byte("\n"))
		}
		name := filepath.Base(path)
		if name == "Go-LICENSE.txt" {
			if err := os.WriteFile(filepath.Join(out, "relay", name), data, 0644); err != nil {
				return err
			}
		}
		if err := add(name, data, mode); err != nil {
			return err
		}
		fmt.Fprintf(&sums, "%x  %s\n", sha256.Sum256(data), name)
	}
	if err := add("SHA256SUMS", sums.Bytes(), 0644); err != nil {
		return err
	}
	if err := z.Close(); err != nil {
		return err
	}
	return os.WriteFile(filepath.Join(out, "server", "TABMP-server.zip"), buf.Bytes(), 0644)
}

func main() {
	if len(os.Args) != 2 {
		log.Fatal("usage: go run ./cmd/bundle <mod output directory>")
	}
	if err := bundle(os.Args[1]); err != nil {
		log.Fatal(err)
	}
}
