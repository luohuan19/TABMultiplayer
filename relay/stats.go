package main

import (
	"log"
	"sync"
	"sync/atomic"
)

// Observe only. The game decides whether to resync and never receives
// checksums synthesized by the relay. Begin restarts numbering at zero.
type comparison struct {
	mu               sync.Mutex
	active, reported bool
	samples          [128]sample
}

type sample struct {
	tick, hash uint64
	side       byte
}

func (c *comparison) check(b []byte, fromHost bool) (uint64, bool) {
	if b[4] != begin && (b[4] != checksum || len(b) != 21) {
		return 0, false
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if b[4] == begin {
		if fromHost {
			clear(c.samples[:])
			c.active, c.reported = true, false
		}
		return 0, false
	}
	if !c.active || c.reported {
		return 0, false
	}
	side := byte(1)
	if fromHost {
		side = 2
	}
	tick, hash := le.Uint64(b[5:]), le.Uint64(b[13:])
	s := &c.samples[tick%uint64(len(c.samples))]
	if s.side != 0 && s.tick == tick && s.side != side {
		c.reported = s.hash != hash
		s.side = 0
		return tick, c.reported
	}
	if s.side == 0 || s.tick <= tick {
		*s = sample{tick, hash, side}
	}
	return 0, false
}

type counters struct {
	inputCopies, inputUploads, fileCopies, fileUploads atomic.Uint64
	downBytes, upBytes, desyncs                        atomic.Uint64
	ready, earlyCopies, echoes, ahead, leadUs          atomic.Uint64
}

func (c *counters) observe(m packet, wireBytes int, literal bool) {
	if m.kind != frame {
		return
	}
	n := uint64(len(m.ids))
	c.downBytes.Add(n * uint64(len(m.data)))
	c.upBytes.Add(uint64(wireBytes))
	switch m.data[4] {
	case inputN:
		c.inputCopies.Add(n)
		if literal {
			c.inputUploads.Add(1)
		}
	case file:
		c.fileCopies.Add(n)
		if literal {
			c.fileUploads.Add(1)
		}
	}
}

func (c *counters) log() {
	log.Printf("Host path totals: InputN uploads=%d copies=%d | File uploads=%d copies=%d | game bytes uplink=%d fanout=%d | desync reports=%d",
		c.inputUploads.Load(), c.inputCopies.Load(), c.fileUploads.Load(), c.fileCopies.Load(),
		c.upBytes.Load(), c.downBytes.Load(), c.desyncs.Load())
	if ready := c.ready.Load(); ready > 0 {
		ahead := c.ahead.Load()
		var mean float64
		if ahead > 0 {
			mean = float64(c.leadUs.Load()) / float64(ahead) / 1000
		}
		log.Printf("Frame sync totals: ready=%d earlyCopies=%d echoes=%d ahead=%d meanLead=%.2fms",
			ready, c.earlyCopies.Load(), c.echoes.Load(), ahead, mean)
	}
}
