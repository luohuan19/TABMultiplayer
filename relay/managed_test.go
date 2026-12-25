package main

import (
	"bufio"
	"context"
	"fmt"
	"io"
	"net"
	"strings"
	"testing"
	"time"
)

func TestLauncherProbe(t *testing.T) {
	s, err := newServer("127.0.0.1", "127.0.0.1")
	if err != nil {
		t.Fatal(err)
	}
	s.playerPort = 27400
	for _, mode := range []string{"RELAY", "SYNC", "BUSY"} {
		s.syncInputs = mode != "RELAY"
		a, b := net.Pipe()
		done := make(chan bool, 1)
		go func() {
			defer b.Close()
			done <- s.acceptLink(b, mode == "BUSY")
		}()
		put(t, a, []byte("TABMP-CHECK/1\n"))
		expect(t, a, []byte("TABMP/1 "+mode+" 27400\n"))
		if <-done {
			t.Fatal("probe was treated as a host")
		}
		expectClose(t, a)
		a.Close()
	}
}

func TestManagedHostLifetime(t *testing.T) {
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	link, guests, game := listen(t), listen(t), listen(t)
	s, err := newServer("127.0.0.1", "127.0.0.1")
	if err != nil {
		t.Fatal(err)
	}
	stopped := make(chan error, 1)
	go func() { stopped <- s.serve(ctx, link, guests) }()
	defer func() {
		cancel()
		if err := <-stopped; err != nil {
			t.Error(err)
		}
	}()
	owner, parent := io.Pipe()
	defer parent.Close()
	reader, writer := io.Pipe()
	defer reader.Close()
	done := make(chan struct{})
	go func() {
		defer close(done)
		defer writer.Close()
		managedHost(ctx, link.Addr().String(), game.Addr().(*net.TCPAddr).Port, owner, writer)
	}()
	lines := make(chan string, 8)
	go func() {
		defer close(lines)
		scanner := bufio.NewScanner(reader)
		for scanner.Scan() {
			lines <- scanner.Text()
		}
	}()
	wait := func(prefix string) {
		t.Helper()
		select {
		case got := <-lines:
			if !strings.HasPrefix(got, prefix) {
				t.Fatalf("expected %q, got %q", prefix, got)
			}
		case <-time.After(6 * time.Second):
			t.Fatalf("timeout waiting for %q", prefix)
		}
	}
	wait("READY ")
	p := &testParty{game: game, joinAddr: guests.Addr().String(), relay: s}
	p.waitReady(t)
	check, err := net.DialTimeout("tcp4", link.Addr().String(), time.Second)
	if err != nil {
		t.Fatal(err)
	}
	defer check.Close()
	put(t, check, []byte(checkMagic))
	expect(t, check, []byte(fmt.Sprintf("TABMP/1 BUSY %d\n", guests.Addr().(*net.TCPAddr).Port)))
	// The check must not evict the actual host.
	client, host := p.join(t, 1)
	p.cloud.close()
	wait("RETRY")
	expectClose(t, client)
	expectClose(t, host)
	wait("READY ")
	p.waitReady(t)
	client, host = p.join(t, 1)
	parent.Close() // Simulate the game exiting, without signalling the helper.
	select {
	case <-done:
	case <-time.After(2 * time.Second):
		t.Fatal("orphaned managed helper")
	}
	expectClose(t, client)
	expectClose(t, host)
}
