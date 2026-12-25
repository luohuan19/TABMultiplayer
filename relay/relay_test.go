package main

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"net"
	"testing"
	"time"
)

// The integration tests use real loopback TCP. The game endpoints below
// supply test data, not a game engine. Their password proofs are opaque.
type testParty struct {
	game     *net.TCPListener
	joinAddr string
	relay    *server
	cloud    *room
}

func listen(t *testing.T) *net.TCPListener {
	t.Helper()
	l, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { l.Close() })
	return l.(*net.TCPListener)
}

func startParty(t *testing.T) *testParty {
	return startPartyMode(t, false)
}

func startPartyMode(t *testing.T, syncInputs bool) *testParty {
	t.Helper()
	game, link, guests := listen(t), listen(t), listen(t)
	s, err := newServer("127.0.0.1", "127.0.0.1")
	if err != nil {
		t.Fatal(err)
	}
	s.syncInputs = syncInputs
	ctx, cancel := context.WithCancel(context.Background())
	stopped := make(chan error, 1)
	go func() { stopped <- s.serve(ctx, link, guests) }()
	bridged := make(chan struct{})
	go func() {
		defer close(bridged)
		bridge(ctx, link.Addr().String(), game.Addr().(*net.TCPAddr).Port, nil)
	}()
	t.Cleanup(func() {
		cancel()
		<-bridged
		if err := <-stopped; err != nil {
			t.Error(err)
		}
	})
	p := &testParty{game: game, joinAddr: guests.Addr().String(), relay: s}
	p.waitReady(t)
	return p
}

func (p *testParty) waitReady(t *testing.T) {
	t.Helper()
	for deadline := time.Now().Add(6 * time.Second); time.Now().Before(deadline); {
		p.relay.mu.Lock()
		r := p.relay.current
		p.relay.mu.Unlock()
		if r != nil && r != p.cloud {
			p.cloud = r
			return
		}
		time.Sleep(5 * time.Millisecond)
	}
	t.Fatal("host did not register")
}

func put(t *testing.T, c net.Conn, data []byte) {
	t.Helper()
	if _, err := c.Write(data); err != nil {
		t.Fatal(err)
	}
}

func expect(t *testing.T, c net.Conn, want []byte) {
	t.Helper()
	b := make([]byte, len(want))
	if _, err := io.ReadFull(c, b); err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(b, want) {
		t.Fatalf("message differs (first bytes %x, want %x)", b[:min(len(b), 32)], want[:min(len(want), 32)])
	}
}

func expectClose(t *testing.T, c net.Conn) {
	t.Helper()
	c.SetReadDeadline(time.Now().Add(3 * time.Second))
	var one [1]byte
	if _, err := c.Read(one[:]); err != io.EOF {
		t.Fatalf("expected EOF, got %v", err)
	}
}

func (p *testParty) connect(t *testing.T) (client, host net.Conn) {
	t.Helper()
	client, err := net.DialTimeout("tcp4", p.joinAddr, time.Second)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { client.Close() })
	p.game.SetDeadline(time.Now().Add(3 * time.Second))
	host, err = p.game.Accept()
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { host.Close() })
	for _, c := range []net.Conn{host, client} {
		c.SetDeadline(time.Now().Add(20 * time.Second))
	}
	hello := append([]byte(gameMagic), bytes.Repeat([]byte{1}, 17)...)
	put(t, host, hello[:3])
	put(t, host, hello[3:])
	expect(t, client, hello)
	return
}

func gameFrame(kind byte, data []byte) []byte {
	b := le.AppendUint32(nil, uint32(len(data)+1))
	return append(append(b, kind), data...)
}

func msgHash(tick, hash uint64) []byte {
	return gameFrame(checksum, le.AppendUint64(le.AppendUint64(nil, tick), hash))
}

// A committed tick with one serialized NetCommand, including a player id,
// a sequence number, an issue time, and a payload. See NetCommand.Write.
func msgInput(player int, tick uint64) []byte {
	b := le.AppendUint64([]byte{byte(player)}, tick)
	b = le.AppendUint16(b, 1)
	b = le.AppendUint16(append(b, byte(player)), 1)
	b = le.AppendUint64(b, tick*33)
	b = le.AppendUint32(b, uint32(tick))
	b = le.AppendUint32(b, 16)
	return gameFrame(inputN, append(b, bytes.Repeat([]byte{byte(player)}, 16)...))
}

func answer(t *testing.T, client, host net.Conn) {
	t.Helper()
	b := append([]byte(gameMagic), bytes.Repeat([]byte{9}, 48)...)
	put(t, client, b[:12])
	put(t, client, b[12:])
	expect(t, host, b)
}

func (p *testParty) join(t *testing.T, player int) (net.Conn, net.Conn) {
	t.Helper()
	client, host := p.connect(t)
	answer(t, client, host)
	ok := append([]byte{0}, bytes.Repeat([]byte{3}, 32)...)
	put(t, host, ok)
	expect(t, client, ok)
	hello := gameFrame(1, append(le.AppendUint32(nil, 10), []byte("\x060.20.2\x00\x01P")...))
	put(t, client, hello)
	expect(t, host, hello)
	welcome := gameFrame(2, append(le.AppendUint32([]byte{1, 0, 1, 'H'}, uint32(player)), 1, 0))
	put(t, host, welcome)
	expect(t, client, welcome)
	return client, host
}

func TestLobbyAndPasswordRejection(t *testing.T) {
	p := startParty(t)
	client, host := p.connect(t)
	put(t, client, []byte(statusMagic))
	expect(t, host, []byte(statusMagic))
	text := []byte("TABMP-STATUS 1\nversion=0.20.2\nstate=running\n")
	reply := append(le.AppendUint32(nil, uint32(len(text))), text...)
	put(t, host, reply)
	host.Close()
	expect(t, client, reply)
	expectClose(t, client)

	client, host = p.connect(t)
	answer(t, client, host)
	put(t, host, []byte{1})
	host.Close()
	expect(t, client, []byte{1})
	expectClose(t, client)
}

// Party repair relies on each connection preserving the host's hold before
// its next InputN and routing large personal corrections to only one player.
func TestPartyRepairTransport(t *testing.T) {
	p := startPartyMode(t, true)
	good, hostGood := p.join(t, 1)
	drifted, hostDrifted := p.join(t, 2)
	repair := func(op byte, payload []byte) []byte {
		data := le.AppendUint64([]byte{10}, 6)
		data = le.AppendUint32(data, uint32(5+len(payload)))
		data = append(le.AppendUint32(data, 1), op)
		return gameFrame(23, append(data, payload...))
	}
	hash := le.AppendUint64(nil, 42)
	start := bytes.Join([][]byte{lineup(3), beginGame(6), repair(3, []byte{11}), msgInput(0, 6), repair(10, hash)}, nil)
	for _, h := range []net.Conn{hostGood, hostDrifted} {
		put(t, h, start)
	}
	expect(t, good, start)
	expect(t, drifted, start)
	dump := repair(4, bytes.Repeat([]byte{1}, 2<<20))
	put(t, drifted, dump)
	expect(t, hostDrifted, dump)
	patch := repair(5, bytes.Repeat([]byte{2}, 1<<20))
	put(t, hostDrifted, patch)
	expect(t, drifted, patch)
	retry := repair(11, nil)
	put(t, drifted, retry)
	expect(t, hostDrifted, retry)
	snapshot := repair(12, bytes.Repeat([]byte{3}, 3<<20))
	put(t, hostDrifted, snapshot)
	expect(t, drifted, snapshot)
	result := repair(6, hash)
	put(t, good, result)
	put(t, drifted, result)
	expect(t, hostGood, result)
	expect(t, hostDrifted, result)
	done := repair(7, []byte("verified"))
	put(t, hostGood, done)
	put(t, hostDrifted, done)
	expect(t, good, done)
	expect(t, drifted, done)
	p.cloud.clock.mu.Lock()
	defer p.cloud.clock.mu.Unlock()
	if p.cloud.clock.round == nil || !p.cloud.clock.round.active {
		t.Fatal("repair interrupted input synchronization")
	}
}

func TestParty(t *testing.T) {
	for _, n := range []int{5, 6} {
		t.Run(fmt.Sprintf("%dPlayers", n), func(t *testing.T) {
			p := startParty(t)
			clients, hosts := make([]net.Conn, n), make([]net.Conn, n)
			for i := 1; i < n; i++ {
				clients[i], hosts[i] = p.join(t, i)
			}
			const size = 2 << 20
			save := le.AppendUint32([]byte("\x0dsession.zxsav"), size)
			save = append(save, bytes.Repeat([]byte{77}, size)...)
			start := bytes.Join([][]byte{
				gameFrame(10, []byte("\x03rec\x00\x01")), gameFrame(file, save), gameFrame(12, nil),
				gameFrame(40, nil), gameFrame(12, nil), gameFrame(begin, make([]byte, 20)),
			}, nil)
			for _, h := range hosts[1:] {
				put(t, h, start)
			}
			for _, c := range clients[1:] {
				expect(t, c, start)
			}
			stats := &p.cloud.stats
			if stats.fileCopies.Load() != uint64(n-1) || stats.fileUploads.Load() != 1 {
				t.Fatal("did not distribute exactly one uploaded save to every client")
			}

			const ticks = 180
			for tick := uint64(0); tick < ticks; tick++ {
				messages := make([][]byte, n)
				checks := make([][]byte, n)
				for i := range messages {
					messages[i] = msgInput(i, tick)
					if i != 0 {
						hash := tick
						if i == n-1 && tick >= 91 {
							hash++
						}
						checks[i] = msgHash(tick, hash)
						put(t, clients[i], append(messages[i], checks[i]...))
					}
				}
				for i := 1; i < n; i++ {
					expect(t, hosts[i], messages[i])
					expect(t, hosts[i], checks[i])
				}
				expected := make([][]byte, n)
				for i := 1; i < n; i++ {
					for j, b := range messages {
						if j != i {
							expected[i] = append(expected[i], b...)
						}
					}
					expected[i] = append(expected[i], msgHash(tick, tick)...)
					put(t, hosts[i], expected[i])
				}
				for i := 1; i < n; i++ {
					expect(t, clients[i], expected[i])
				}
			}
			if got := stats.inputUploads.Load(); got != uint64(n*ticks) {
				t.Fatalf("input uploads %d", got)
			}
			if got := stats.inputCopies.Load(); got != uint64((n-1)*(n-1)*ticks) {
				t.Fatalf("input copies %d", got)
			}
			if got := stats.desyncs.Load(); got != 1 {
				t.Fatalf("desync reports %d", got)
			}

			// A leave and a rejoin use separate streams. Only the host
			// initiates resync, and the changed save must not use old data.
			clients[1].Close()
			expectClose(t, hosts[1])
			clients[1], hosts[1] = p.join(t, 1)
			save[len(save)-1]++
			resync := bytes.Join([][]byte{gameFrame(24, []byte("\x01R")), gameFrame(10, []byte("\x03rec\x01\x00")), gameFrame(file, save), gameFrame(12, nil), gameFrame(begin, make([]byte, 20))}, nil)
			for i := 1; i < n; i++ {
				put(t, hosts[i], resync)
			}
			for i := 1; i < n; i++ {
				expect(t, clients[i], resync)
			}
			if stats.fileUploads.Load() != 2 {
				t.Fatal("new save was not uploaded exactly once")
			}
			put(t, hosts[n-1], msgHash(0, 1))
			expect(t, clients[n-1], msgHash(0, 1))
			put(t, clients[n-1], msgHash(0, 2))
			expect(t, hosts[n-1], msgHash(0, 2))
			if stats.desyncs.Load() != 2 {
				t.Fatal("old checksums leaked across Begin")
			}
		})
	}
}

func TestHostReconnect(t *testing.T) {
	p := startParty(t)
	client, host := p.join(t, 1)
	p.cloud.close()
	expectClose(t, client)
	expectClose(t, host)
	p.waitReady(t)
	client, host = p.join(t, 1)
	b := msgInput(0, 0)
	put(t, host, b)
	expect(t, client, b)
}
