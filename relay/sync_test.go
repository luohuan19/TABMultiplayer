package main

import (
	"bytes"
	"fmt"
	"net"
	"testing"
	"time"
)

func emptyCommit(slot int, tick uint64) []byte {
	return gameFrame(inputN, le.AppendUint16(le.AppendUint64([]byte{byte(slot)}, tick), 0))
}

func lineup(n int) []byte {
	b := le.AppendUint32(nil, uint32(n))
	for i := 0; i < n; i++ {
		b = append(le.AppendUint32(b, uint32(i)), 1, byte('A'+i))
	}
	return gameFrame(rosterMsg, b)
}

func beginGame(delay uint32) []byte {
	return gameFrame(begin, le.AppendUint32(make([]byte, 16), delay))
}

// A player can remain connected while it no longer commits. Don't let an
// old sync window optimistically send InputN across the ownership change.
func TestBackgroundCatchUp(t *testing.T) {
	p := startPartyMode(t, true)
	players, hosts := make([]net.Conn, 6), make([]net.Conn, 6)
	for i := 1; i < 6; i++ {
		players[i], hosts[i] = p.join(t, i)
	}
	for i := 1; i < 6; i++ {
		start := append(lineup(6), beginGame(6)...)
		put(t, hosts[i], start)
		expect(t, players[i], start)
	}
	active := func() bool {
		s := p.cloud.clock
		s.mu.Lock()
		defer s.mu.Unlock()
		return s.round != nil && s.round.active
	}
	if !active() {
		t.Fatal("sync inactive at start")
	}
	recovery := func(op byte, tick, value uint64) []byte {
		b := le.AppendUint32(make([]byte, 8), 1)
		b = le.AppendUint64(append(b, op, 3), tick)
		return gameFrame(catchUpMsg, le.AppendUint64(b, value))
	}
	stop := recovery(1, 2, 0)
	put(t, hosts[3], stop)
	expect(t, players[3], stop)
	if active() {
		t.Fatal("old sync window survived catch-up")
	}
	reply := recovery(2, 7, 0)
	put(t, players[3], reply)
	expect(t, hosts[3], reply)
	broadcast := func(data []byte) {
		for i := 1; i < 6; i++ {
			put(t, hosts[i], data)
		}
		for i := 1; i < 6; i++ {
			expect(t, players[i], data)
		}
	}
	offer := recovery(8, 6, 2)
	put(t, hosts[3], offer)
	expect(t, players[3], offer)
	broadcast(recovery(3, 7, 2))
	// Only slot 3 receives the colony packet. Even at the size limit the
	// confirmation must stay behind it. A fallback uses the same live stream.
	numbers := le.AppendUint64(le.AppendUint32(make([]byte, 8), 1), 6)
	numbers = append(numbers, bytes.Repeat([]byte{42}, 64*1024-len(numbers))...)
	boundary := append(gameFrame(44, numbers), msgHash(6, 105)...)
	put(t, hosts[3], boundary)
	expect(t, players[3], boundary)
	load := recovery(9, 6, 0)
	put(t, players[3], load)
	expect(t, hosts[3], load)
	var traffic []byte
	for tick := uint64(8); tick < 258; tick++ {
		traffic = append(traffic, msgInput(0, tick)...)
		traffic = append(traffic, msgHash(tick, tick+99)...)
	}
	broadcast(traffic)
	progress := recovery(7, 150, 0)
	put(t, players[3], progress)
	expect(t, hosts[3], progress)
	for tick := uint64(250); tick < 258; tick++ {
		proof := recovery(4, tick, tick+99)
		put(t, players[3], proof)
		expect(t, hosts[3], proof)
	}
	broadcast(recovery(5, 7, 282))
	first := msgInput(3, 282)
	put(t, players[3], first)
	expect(t, hosts[3], first)
	if active() || p.cloud.stats.earlyCopies.Load() != 0 {
		t.Fatal("catch-up frames reactivated a stale roster")
	}
}

// The host withholds the normal idle echoes until the clients have read
// complete input sets. A pure relay would time out at the first tick.
func TestCloudSync(t *testing.T) {
	for _, n := range []int{5, 6} {
		t.Run(fmt.Sprintf("%dPlayers", n), func(t *testing.T) {
			p := startPartyMode(t, true)
			clients, hosts := make([]net.Conn, n), make([]net.Conn, n)
			for i := 1; i < n; i++ {
				clients[i], hosts[i] = p.join(t, i)
			}
			start := append(lineup(n), beginGame(6)...)
			for i := 1; i < n; i++ {
				put(t, hosts[i], start)
				expect(t, clients[i], start)
			}
			// The optional memory repair extension carries 16 extra bytes on
			// client checksums. Row data and patches must stay on one stream,
			// ordered ahead of the next input, without disabling idle forwarding.
			probe := gameFrame(checksum, make([]byte, 32))
			for i := 1; i < n; i++ {
				put(t, clients[i], probe)
				expect(t, hosts[i], probe)
			}
			repair := func(op byte, payload int) []byte {
				body := le.AppendUint64([]byte{10}, 6)
				body = le.AppendUint32(body, uint32(payload+5))
				body = append(le.AppendUint32(body, 1), op)
				return gameFrame(23, append(body, make([]byte, payload)...))
			}
			rows, patch := repair(16, 8+9000*20), repair(17, 96*1024)
			put(t, clients[1], rows)
			expect(t, hosts[1], rows)
			put(t, hosts[1], patch)
			expect(t, clients[1], patch)
			var early uint64
			const ticks = syncWindow + 6
			for tick := uint64(6); tick < 6+ticks; tick++ {
				msgs := make([][]byte, n)
				for i := range msgs {
					msgs[i] = emptyCommit(i, tick)
				}
				order := tick%4 == 0
				if order {
					msgs[1] = msgInput(1, tick)
				}
				// Exercise both arrival orders and a control message before a tick.
				control := gameFrame(23, []byte{10, 1})
				sendHost := func() {
					for i := 1; i < n; i++ {
						put(t, hosts[i], append(control, msgs[0]...))
					}
					for i := 1; i < n; i++ {
						expect(t, clients[i], control)
						expect(t, clients[i], msgs[0])
					}
				}
				if tick%2 == 0 {
					sendHost()
				}
				for i := 1; i < n; i++ {
					put(t, clients[i], msgs[i])
					expect(t, hosts[i], msgs[i])
				}
				if tick%2 != 0 {
					sendHost()
				}
				for i := 1; i < n; i++ {
					if order && i != 1 {
						// A non-idle operation only reaches the recipient via the host.
						put(t, hosts[i], msgs[1])
						expect(t, clients[i], msgs[1])
					}
					for j := 1; j < n; j++ {
						if i != j && !(order && j == 1) {
							expect(t, clients[i], msgs[j])
							early++
						}
					}
				}
				// Real echoes arrive in reverse source order. Only a byte-identical
				// idle commit can be suppressed. The following checksum must arrive.
				for i := 1; i < n; i++ {
					var original []byte
					for j := n - 1; j > 0; j-- {
						if i != j && !(order && j == 1) {
							original = append(original, msgs[j]...)
						}
					}
					put(t, hosts[i], append(original, msgHash(tick, tick)...))
				}
				for i := 1; i < n; i++ {
					expect(t, clients[i], msgHash(tick, tick))
				}
			}
			stats := &p.cloud.stats
			if stats.ready.Load() != uint64((n-1)*ticks) || stats.ahead.Load() != stats.ready.Load() ||
				stats.earlyCopies.Load() != early || stats.echoes.Load() != early || stats.leadUs.Load() == 0 {
				stats.log()
				t.Fatal("incomplete sync or missing idle echo")
			}
			// The same slots and seed can be reused on a fresh save. No idle
			// frame from the previous timeline can satisfy this tick.
			// The host waits for every client to load before issuing Begin.
			for i := 1; i < n; i++ {
				reset := gameFrame(resyncMsg, []byte{1, 'R'})
				put(t, hosts[i], reset)
				expect(t, clients[i], reset)
			}
			for i := 1; i < n; i++ {
				put(t, hosts[i], start)
				expect(t, clients[i], start)
			}
			put(t, hosts[1], emptyCommit(0, 6))
			expect(t, clients[1], emptyCommit(0, 6))
			// No old commit should be waiting before this control message.
			pause := gameFrame(21, []byte{1})
			put(t, hosts[1], pause)
			expect(t, clients[1], pause)
			for i := 1; i < n; i++ {
				put(t, clients[i], emptyCommit(i, 6))
				expect(t, hosts[i], emptyCommit(i, 6))
			}
			for i := 2; i < n; i++ {
				expect(t, clients[1], emptyCommit(i, 6))
				put(t, hosts[1], emptyCommit(i, 6))
				early++
			}
			put(t, hosts[1], gameFrame(dropMsg, []byte{2}))
			expect(t, clients[1], gameFrame(dropMsg, []byte{2}))
			put(t, hosts[1], emptyCommit(2, 6))
			expect(t, clients[1], emptyCommit(2, 6))
			if stats.earlyCopies.Load() != early {
				t.Fatal("idle frames leaked across restart")
			}
		})
	}
}

func TestSyncRequiresWholeParty(t *testing.T) {
	s, pp := newSyncFixture(t, 4)
	// One guest now joins the host directly. Incomplete cloud membership
	// must leave traffic untouched even when every visible guest is idle.
	s.leave(pp[3])
	for i := 1; i <= 2; i++ {
		syncSend(t, s, pp[i], lineup(4))
		syncSend(t, s, pp[i], beginGame(3))
		s.fromPlayer(pp[i], emptyCommit(i, 3))
	}
	syncSend(t, s, pp[1], emptyCommit(0, 3))
	if len(pp[1].out) != 0 || s.stats.earlyCopies.Load() != 0 {
		t.Fatal("incomplete roster allowed early delivery")
	}
	syncSend(t, s, pp[1], emptyCommit(2, 3))
	syncSend(t, s, pp[1], msgInput(3, 3))
}

func newSyncFixture(t *testing.T, n int) (*frameSync, []*peer) {
	t.Helper()
	s := &frameSync{stats: &counters{}}
	players := make([]*peer, n)
	for i := 1; i < n; i++ {
		p := &peer{id: uint32(i), out: make(chan packet, 16)}
		players[i] = p
		s.fromPlayer(p, gameFrame(helloMsg, append(le.AppendUint32(nil, 10), []byte("\x060.20.2")...)))
		syncSend(t, s, p, gameFrame(welcomeMsg, append(le.AppendUint32([]byte{1, 0, 0}, uint32(i)), 1)))
		syncSend(t, s, p, lineup(n))
		syncSend(t, s, p, beginGame(3))
	}
	if s.round == nil || !s.round.active {
		t.Fatal("sync did not engage")
	}
	return s, players
}

func syncSend(t *testing.T, s *frameSync, p *peer, b []byte) {
	t.Helper()
	if !s.fromHost(p, single(frame, p.id, b)) {
		t.Fatal("host queue rejected message")
	}
	syncRead(t, p, b)
}

func syncRead(t *testing.T, p *peer, want []byte) {
	t.Helper()
	select {
	case got := <-p.out:
		if !bytes.Equal(got.data, want) {
			t.Fatalf("unexpected frame %x, want %x", got.data, want)
		}
	default:
		t.Fatal("frame missing")
	}
}

func TestSyncBarriers(t *testing.T) {
	s, pp := newSyncFixture(t, 4)
	a := pp[1]
	syncSend(t, s, a, emptyCommit(0, 3))
	s.fromPlayer(a, emptyCommit(1, 3))
	s.fromPlayer(pp[2], emptyCommit(2, 3))
	if len(a.out) != 0 {
		t.Fatal("missing player treated as idle")
	}
	s.fromPlayer(pp[3], msgInput(3, 3))
	syncSend(t, s, a, emptyCommit(0, 4))
	for i := 1; i < len(pp); i++ {
		s.fromPlayer(pp[i], emptyCommit(i, 4))
	}
	if len(a.out) != 0 || len(pp[2].out) != 0 {
		t.Fatal("unconfirmed order, prior tick or host commit bypassed")
	}
	syncSend(t, s, a, msgInput(3, 3))
	syncRead(t, a, emptyCommit(2, 3))
	syncRead(t, a, emptyCommit(2, 4))
	syncRead(t, a, emptyCommit(3, 4))
	// An unexpected body must be delivered and disable the accelerator.
	syncSend(t, s, a, msgInput(2, 3))
	if s.round != nil {
		t.Fatal("unmatched echo ignored")
	}
}

func TestSyncFallback(t *testing.T) {
	for _, why := range []string{"slot", "tick", "size", "host gap", "drop", "leave", "protocol", "roster", "full queue"} {
		t.Run(why, func(t *testing.T) {
			s, pp := newSyncFixture(t, 3)
			a, b := pp[1], pp[2]
			switch why {
			case "slot":
				s.fromPlayer(a, emptyCommit(2, 3))
			case "tick":
				s.fromPlayer(a, emptyCommit(1, 4))
			case "size":
				s.fromPlayer(a, emptyCommit(1, 3)[:15])
			case "host gap":
				syncSend(t, s, a, emptyCommit(0, 5))
			case "drop":
				syncSend(t, s, a, gameFrame(dropMsg, []byte{2}))
			case "leave":
				s.leave(b)
			case "protocol":
				syncSend(t, s, a, gameFrame(begin, make([]byte, 24)))
			case "roster":
				syncSend(t, s, a, lineup(4))
			case "full queue":
				syncSend(t, s, a, emptyCommit(0, 3))
				a.out = make(chan packet, 1)
				a.out <- packet{kind: raw}
				s.fromPlayer(a, emptyCommit(1, 3))
				s.fromPlayer(b, emptyCommit(2, 3))
				if s.stats.earlyCopies.Load() != 0 {
					t.Fatal("dropped input counted as delivered")
				}
				<-a.out
				syncSend(t, s, a, emptyCommit(2, 3))
				return
			}
			if s.round != nil || s.stats.earlyCopies.Load() != 0 {
				t.Fatal("did not revert to normal relay")
			}
			syncSend(t, s, a, msgInput(0, 10))
		})
	}
}

func TestSyncMetadata(t *testing.T) {
	if rosterMask(lineup(6)[5:]) != 63 || rosterMask(lineup(2)[5:]) != 0 ||
		rosterMask(lineup(5)[5:10]) != 0 || welcomeSlot([]byte{1, 128}) != 0 {
		t.Fatal("invalid session metadata accepted")
	}
	s, pp := newSyncFixture(t, 3)
	for i := 1; i < 3; i++ {
		s.fromPlayer(pp[i], emptyCommit(i, 3))
	}
	syncSend(t, s, pp[1], emptyCommit(0, 3))
	syncRead(t, pp[1], emptyCommit(2, 3))
	time.Sleep(time.Millisecond)
	if !s.fromHost(pp[1], single(frame, 1, emptyCommit(2, 3))) || s.stats.ahead.Load() != 1 ||
		s.stats.leadUs.Load() < 500 || len(pp[1].out) != 0 {
		t.Fatal("echo timing or suppression failed")
	}
}
