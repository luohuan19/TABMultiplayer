package main

import (
	"bufio"
	"bytes"
	"math/rand"
	"net"
	"testing"
)

// No sockets or simulated network latency. The next input is submitted only
// after the previous one is visible to the other end of the host link.
func BenchmarkHostInput(b *testing.B) {
	local, cloud := net.Pipe()
	r := newRoom(local, "local game")
	done := make(chan struct{})
	go func() {
		defer close(done)
		_ = r.writeLink()
	}()
	defer func() {
		r.close()
		cloud.Close()
		<-done
	}()
	rd := bufio.NewReader(cloud)
	b.ReportAllocs()
	b.ResetTimer()
	for i := 0; i < b.N; i++ {
		data := emptyCommit(0, uint64(i))
		r.send(single(frame, 1, data))
		got, err := readPacket(rd, false)
		if err != nil || got.kind != frame || !bytes.Equal(got.data, data) {
			b.Fatalf("host input %d: %v", i, err)
		}
	}
}

func TestBroadcastPreservesEachStream(t *testing.T) {
	var enc, dec cache
	// Randomized stream interleaving, repeated commands, late references
	// and enough distinct frames to wrap the FIFO several times.
	rng := rand.New(rand.NewSource(42))
	var want, got [8]bytes.Buffer
	for batch := 0; batch < 600; batch++ {
		list := make([]packet, 0, 48)
		for j := 0; j < 48; j++ {
			id := uint32(1 + rng.Intn(7))
			data := msgInput(1, uint64(batch*16+rng.Intn(16)))
			if j%13 == 0 {
				data = gameFrame(21, []byte{1})
			}
			list = append(list, single(frame, id, data))
			want[id].Write(data)
		}
		var wire bytes.Buffer
		for _, m := range enc.encode(list) {
			if err := m.writeTo(&wire); err != nil {
				t.Fatal(err)
			}
		}
		for wire.Len() != 0 {
			m, err := readPacket(&wire, false)
			if err != nil {
				t.Fatal(err)
			}
			if err := dec.decode(&m); err != nil {
				t.Fatal(err)
			}
			for _, id := range m.ids {
				got[id].Write(m.data)
			}
		}
	}
	for i := range want {
		if !bytes.Equal(got[i].Bytes(), want[i].Bytes()) {
			t.Fatalf("stream %d lost ordering or data", i)
		}
	}
}

func TestBroadcastAndLateCopy(t *testing.T) {
	var enc, dec cache
	b := msgInput(1, 12)
	first := enc.encode([]packet{single(frame, 2, b), single(frame, 3, b), single(frame, 4, b)})
	if len(first) != 1 || len(first[0].ids) != 3 || first[0].kind != frame {
		t.Fatal("expected one multicast")
	}
	// The server may have already disconnected all original recipients.
	if err := dec.decode(&first[0]); err != nil {
		t.Fatal(err)
	}
	next := enc.encode([]packet{single(frame, 5, b)})[0]
	if next.kind != reference || len(next.data) != 2 {
		t.Fatal("expected compact reference")
	}
	if err := dec.decode(&next); err != nil || !bytes.Equal(next.data, b) {
		t.Fatal("reference failed")
	}
}

func TestInvalidRecords(t *testing.T) {
	for _, m := range []packet{
		single(99, 1, nil), single(frame, 0, msgInput(1, 2)),
		single(frame, 1, []byte{3, 0, 0, 0, 22}),
		{frame, []uint32{1, 1}, msgInput(1, 2)},
		{raw, []uint32{1, 2}, []byte("bad")},
		single(openStream, 1, nil),
	} {
		var buf bytes.Buffer
		if err := m.writeTo(&buf); err != nil {
			t.Fatal(err)
		}
		if _, err := readPacket(&buf, false); err == nil {
			t.Fatalf("accepted invalid record %v", m)
		}
	}
	var c cache
	for _, i := range []uint16{0, cacheSlots, 65535} {
		m := single(reference, 1, le.AppendUint16(nil, i))
		if c.decode(&m) == nil {
			t.Fatal("accepted missing slot")
		}
	}
	for _, size := range []uint32{0, maxFrame + 1, 0xffffffff} {
		if _, err := readFrame(bytes.NewReader(le.AppendUint32(nil, size)), maxFrame); err == nil {
			t.Fatal("bad size accepted")
		}
	}
}

func TestListenerPolicy(t *testing.T) {
	for _, s := range []string{"0.0.0.0", "::", "203.0.113.1", "100.128.0.1", "localhost", ""} {
		if _, err := privateIP(s); err == nil {
			t.Fatalf("accepted %s", s)
		}
	}
	if _, err := newServer("100.64.1.1", "100.64.1.2,100.64.1.2"); err == nil {
		t.Fatal("duplicate player")
	}
	if _, err := newServer("100.64.1.1", ""); err == nil {
		t.Fatal("missing allowlist")
	}
	s, err := newServer("100.64.1.1", "100.64.1.2,100.64.1.3")
	if err != nil {
		t.Fatal(err)
	}
	// Local connections are absent from both lists.
	for _, accept := range []func(net.Listener) error{s.acceptHosts, s.acceptPlayers} {
		l := listen(t)
		go accept(l)
		c, err := net.Dial("tcp4", l.Addr().String())
		if err != nil {
			t.Fatal(err)
		}
		expectClose(t, c)
		c.Close()
		l.Close()
	}
}

func TestSlowReceiverIsIsolated(t *testing.T) {
	a, b := net.Pipe()
	defer b.Close()
	r := newRoom(a, "")
	defer r.close()
	r.sendQ = make(chan packet, 1)
	src, dst := net.Pipe()
	defer dst.Close()
	p := &peer{room: r, conn: src, id: 1, done: make(chan struct{}), out: make(chan packet, 1)}
	r.peers[1] = p
	p.deliver(single(frame, 1, msgInput(0, 0)))
	p.deliver(single(frame, 1, msgInput(0, 1)))
	if len(r.peers) != 0 || len(r.sendQ) != 1 || (<-r.sendQ).kind != endStream {
		t.Fatal("lagging stream not closed")
	}
	select {
	case <-r.done:
		t.Fatal("room was closed")
	default:
	}
}
