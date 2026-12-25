package main

import (
	"bytes"
	"encoding/binary"
	"log"
	"math/bits"
	"sync"
	"time"
)

// Only protocol 10, shared by the original 0.20.2 and the party repair
// build. The Windows host still owns the simulation and the game clock.
const (
	helloMsg     = 1
	welcomeMsg   = 2
	syncStartMsg = 10
	resyncMsg    = 24
	byeMsg       = 31
	rosterMsg    = 38
	dropMsg      = 39
	catchUpMsg   = 43
	syncWindow   = 128
)

type syncSeat struct {
	compatible   bool
	slot, roster byte
}

type frameSync struct {
	mu    sync.Mutex
	stats *counters
	round *syncRound
}

// Only actual, exactly 16-byte, empty InputN frames can take the shorter
// path. No payloads, inferred no-ops, predictions or timeout substitutions.
type syncRound struct {
	roster, started byte
	begin           [20]byte
	active          bool
	peers           [8]*peer
	input           [8]uint64 // next expected client input by source
	idle            [8][syncWindow][]byte
	dst             [8]syncTarget
}

type syncTarget struct {
	complete uint64    // next tick without a full set of inputs
	sent     [8]uint64 // next per-source tick to enqueue for this recipient
	echo     [8]uint64 // next original per-source tick expected from the host
	early    [syncWindow]struct {
		tick uint64
		when time.Time
	}
}

// BinaryWriter strings carry a 7-bit byte count. Skip them without
// allocating or retaining names or engine identifiers.
func skipText(b []byte) []byte {
	n, used := binary.Uvarint(b)
	if used <= 0 || used > 5 || n > uint64(len(b)-used) {
		return nil
	}
	return b[used+int(n):]
}

func welcomeSlot(b []byte) byte {
	if len(b) < 1 || b[0] != 1 {
		return 0
	}
	b = skipText(skipText(b[1:])) // reason, host name
	if len(b) < 5 || b[4] != 1 {
		return 0
	}
	slot := le.Uint32(b)
	if slot < 1 || slot > 7 {
		return 0
	}
	return byte(slot)
}

func rosterMask(b []byte) byte {
	if len(b) < 4 {
		return 0
	}
	n := le.Uint32(b)
	if n < 3 || n > 8 {
		return 0
	}
	b = b[4:]
	var mask byte
	for i := uint32(0); i < n; i++ {
		if len(b) < 4 || le.Uint32(b) > 7 {
			return 0
		}
		mask |= 1 << b[0]
		b = skipText(b[4:])
		if b == nil {
			return 0
		}
	}
	if len(b) != 0 || mask&1 == 0 || bits.OnesCount8(mask) != int(n) {
		return 0
	}
	return mask
}

func (s *frameSync) fallback(why string) {
	if s.round != nil && s.round.active {
		log.Printf("Frame sync off (%s), continuing via host", why)
	}
	s.round = nil
}

func (s *frameSync) leave(p *peer) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.round != nil && s.round.peers[p.seat.slot] == p {
		s.fallback("player left")
	}
	p.seat = syncSeat{}
}

func (s *frameSync) start(p *peer, b []byte) {
	mask, slot := p.seat.roster, p.seat.slot
	p.seat.roster = 0
	if !p.seat.compatible || slot == 0 || mask&(1<<slot) == 0 || len(b) != 20 {
		s.fallback("unsupported session")
		return
	}
	delay := uint64(le.Uint32(b[16:]))
	if delay < 1 || delay > 30 {
		s.fallback("unknown delay")
		return
	}
	if s.round == nil {
		s.round = &syncRound{roster: mask, started: 1}
		copy(s.round.begin[:], b)
	}
	r := s.round
	if r.roster != mask || !bytes.Equal(r.begin[:], b) || r.peers[slot] != nil {
		s.fallback("inconsistent start")
		return
	}
	r.started |= 1 << slot
	r.peers[slot] = p
	r.input[slot] = delay
	d := &r.dst[slot]
	d.complete = delay
	for i := range d.sent {
		d.sent[i], d.echo[i] = delay, delay
	}
	if r.started == mask {
		r.active = true
		log.Printf("Frame sync active: %d players, first input tick %d", bits.OnesCount8(mask), delay)
		s.flushAll()
	}
}

func validInput(b []byte) bool {
	return len(b) >= 16 && b[5] < 8 && (le.Uint16(b[14:]) == 0) == (len(b) == 16)
}

func (s *frameSync) fromPlayer(p *peer, b []byte) {
	if b[4] != helloMsg && b[4] != inputN {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if b[4] == helloMsg {
		if p.seat.slot == 0 {
			p.seat.compatible = len(b) >= 16 && le.Uint32(b[5:]) == 10 &&
				bytes.HasPrefix(b[9:], []byte("\x060.20.2"))
		}
		return
	}
	r, src := s.round, p.seat.slot
	if r == nil || r.peers[src] != p {
		return
	}
	if !validInput(b) || b[5] != src || le.Uint64(b[6:]) != r.input[src] {
		s.fallback("unexpected client input")
		return
	}
	t := r.input[src]
	r.input[src]++
	i := t % syncWindow
	r.idle[src][i] = nil
	if len(b) == 16 {
		r.idle[src][i] = b
	}
	s.flushAll()
}

// Normal delivery and early copies share this serialization point. The
// cloud never queues an input ahead of an earlier one from that source.
func (s *frameSync) fromHost(p *peer, m packet) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	b := m.data
	switch b[4] {
	case welcomeMsg:
		if p.seat.compatible && p.seat.slot == 0 {
			p.seat.slot = welcomeSlot(b[5:])
		}
	case syncStartMsg, resyncMsg, byeMsg, dropMsg, catchUpMsg:
		s.fallback("session boundary")
		p.seat.roster = 0
	case rosterMsg:
		if s.round != nil && s.round.active {
			s.fallback("roster change")
		}
		p.seat.roster = rosterMask(b[5:])
	case begin:
		// The recipient must get Begin before any accelerated message.
		if !p.offer(m) {
			s.fallback("receiver full")
			return false
		}
		s.start(p, b[5:])
		return true
	case inputN:
		dst, r := p.seat.slot, s.round
		if r != nil && r.peers[dst] == p {
			return s.hostInput(p, m, dst)
		}
	}
	return p.offer(m)
}

func (s *frameSync) hostInput(p *peer, m packet, dst byte) bool {
	b, r := m.data, s.round
	d := &r.dst[dst]
	if !validInput(b) || b[5] == dst || r.roster&(1<<b[5]) == 0 ||
		d.echo[b[5]] != le.Uint64(b[6:]) {
		s.fallback("unexpected host input")
		return p.offer(m)
	}
	src, t := b[5], le.Uint64(b[6:])
	d.echo[src]++
	if t < d.sent[src] {
		// InputN has no fields besides slot, tick and command count for
		// an idle commit. Match the original before suppressing the echo.
		if len(b) != 16 || !bytes.Equal(b, r.idle[src][t%syncWindow]) {
			s.fallback("unmatched echo")
			return p.offer(m)
		}
		s.stats.echoes.Add(1)
		s.measure(d, dst, t)
		return true
	}
	if !p.offer(m) {
		s.fallback("receiver full")
		return false
	}
	d.sent[src]++
	s.flush(dst)
	return true
}

func (s *frameSync) flushAll() {
	if r := s.round; r != nil && r.active {
		for i, p := range r.peers {
			if p != nil {
				s.flush(byte(i))
			}
		}
	}
}

func (s *frameSync) flush(dst byte) {
	r := s.round
	if !r.active {
		return
	}
	d := &r.dst[dst]
	// Require the host's real commit on this exact stream. In particular,
	// a repair hold sent before that commit cannot be overtaken.
	for d.complete < d.sent[0] {
		t := d.complete
		var missing byte
		for i, p := range r.peers {
			if p == nil {
				continue
			}
			if r.input[i] <= t {
				return
			}
			if byte(i) == dst || d.sent[i] > t {
				continue
			}
			empty := r.idle[i][t%syncWindow]
			if d.sent[i] != t || empty == nil || le.Uint64(empty[6:]) != t {
				return // actual game orders always require this recipient's host copy
			}
			missing |= 1 << i
		}
		if missing != 0 {
			p := r.peers[dst]
			for i := range d.sent {
				if missing&(1<<i) == 0 {
					continue
				}
				if !p.offer(single(frame, p.id, r.idle[i][t%syncWindow])) {
					return // original will follow on the normal path
				}
				d.sent[i]++
				s.stats.earlyCopies.Add(1)
			}
			e := &d.early[t%syncWindow]
			e.tick, e.when = t, time.Now()
		}
		d.complete++
		s.stats.ready.Add(1)
	}
}

// Time from a complete set at the cloud to the last matching host echo.
// Excludes the final hop to the recipient and any local simulation time.
func (s *frameSync) measure(d *syncTarget, dst byte, t uint64) {
	e := &d.early[t%syncWindow]
	if e.tick != t || e.when.IsZero() {
		return
	}
	for i, p := range s.round.peers {
		if p != nil && byte(i) != dst && d.echo[i] <= t {
			return
		}
	}
	s.stats.leadUs.Add(uint64(time.Since(e.when).Microseconds()))
	s.stats.ahead.Add(1)
	e.when = time.Time{}
}
