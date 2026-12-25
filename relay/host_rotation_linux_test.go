package main

import (
	"context"
	"net"
	"net/netip"
	"testing"
	"time"
)

// Linux routes 127/8 locally. Use separate source IPs to exercise admission
// without relying on the NetBird client or a particular machine configuration.
func TestRotatingHosts(t *testing.T) {
	const first = "127.0.0.2"
	const second = "127.0.0.3"
	const outsider = "127.0.0.4"
	s, err := newServer("players", first+","+second)
	if err != nil {
		t.Fatal(err)
	}
	fixed, err := newServer(first, second)
	if err != nil || fixed.mayHost(netip.MustParseAddr(second)) || !fixed.mayHost(netip.MustParseAddr(first)) {
		t.Fatal("fixed host policy changed")
	}
	if _, err := newServer("players", ""); err == nil {
		t.Fatal("rotating host requires an explicit player list")
	}
	if _, err := newServer("", first); err == nil {
		t.Fatal("empty host must not opt in to group hosting")
	}
	ctx, cancel := context.WithCancel(context.Background())
	link, guests := listen(t), listen(t)
	stopped := make(chan error, 1)
	go func() { stopped <- s.serve(ctx, link, guests) }()
	defer func() {
		cancel()
		if err := <-stopped; err != nil {
			t.Error(err)
		}
	}()
	dial := func(source string, listener net.Listener) net.Conn {
		t.Helper()
		d := net.Dialer{Timeout: time.Second, LocalAddr: &net.TCPAddr{IP: net.ParseIP(source)}}
		c, err := d.Dial("tcp4", listener.Addr().String())
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() { c.Close() })
		return c
	}
	// Only listed devices can open the host or player connection.
	expectClose(t, dial(outsider, link))
	a := dial(first, link)
	if err := identify(a); err != nil {
		t.Fatal(err)
	}
	p := &testParty{relay: s}
	p.waitReady(t)
	expectClose(t, dial(outsider, guests))
	if identify(dial(second, link)) == nil {
		t.Fatal("second host displaced active room")
	}
	s.mu.Lock()
	same := p.cloud == s.current
	s.mu.Unlock()
	if !same {
		t.Fatal("first room was lost")
	}
	a.Close()
	for deadline := time.Now().Add(3 * time.Second); ; {
		s.mu.Lock()
		free := s.current == nil
		s.mu.Unlock()
		if free {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("room not released")
		}
		time.Sleep(5 * time.Millisecond)
	}
	if err := identify(dial(second, link)); err != nil {
		t.Fatal("new host could not start a new room", err)
	}
	p.waitReady(t)
}
