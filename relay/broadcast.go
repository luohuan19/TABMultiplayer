package main

import (
	"bytes"
	"crypto/sha256"
	"errors"
)

// Only a host-approved copy of a game message can seed a broadcast.
// Never infer who should receive an input from a roster. TABMP itself
// selects the recipients (for example, it omits the player who sent it).
func cacheable(m packet) bool {
	if m.kind != frame {
		return false
	}
	switch m.data[4] {
	case inputN, checksum, file, gameLog:
		return true
	}
	return false
}

const (
	cacheSlots = 1024
	cacheBytes = 128 << 20
)

type digest = [sha256.Size]byte

// Both sides advance the same FIFO on each literal cacheable frame, even
// if its recipient has left. References never change the FIFO. Only the
// encoder needs to index contents. Disconnecting discards the entire FIFO.
type cache struct {
	data               [cacheSlots][]byte
	keys               [cacheSlots]digest
	index              map[digest]int
	first, count, used int
}

func (c *cache) add(b []byte, key digest) {
	for c.count == cacheSlots || c.used+len(b) > cacheBytes {
		i := c.first
		c.used -= len(c.data[i])
		if c.index != nil && c.index[c.keys[i]] == i {
			delete(c.index, c.keys[i])
		}
		c.data[i] = nil
		c.first = (i + 1) % cacheSlots
		c.count--
	}
	i := (c.first + c.count) % cacheSlots
	c.data[i] = b
	if c.index != nil {
		c.keys[i] = key
		c.index[key] = i
	}
	c.count++
	c.used += len(b)
}

// Group identical, adjacent-in-each-stream messages into a single upload
// with an explicit list of recipients. A late copy (including a save sent
// sequentially) needs only a slot reference. Never reorder two messages
// in one stream, or collapse repeated commands for the same recipient.
func (c *cache) encode(batch []packet) []packet {
	if c.index == nil {
		c.index = make(map[digest]int)
	}
	last := make(map[uint32]int)
	group := make(map[digest]int)
	out := batch[:0]
	for _, m := range batch {
		id := m.ids[0]
		if cacheable(m) {
			key := sha256.Sum256(m.data)
			slot, hit := c.index[key]
			if hit && bytes.Equal(c.data[slot], m.data) {
				i, found := group[key]
				if found && last[id] <= i && len(out[i].ids) < maxStreams {
					out[i].ids = append(out[i].ids, id)
					last[id] = i + 1
					continue
				}
				m.kind = reference
				m.data = le.AppendUint16(nil, uint16(slot))
			} else {
				c.add(m.data, key)
			}
			group[key] = len(out)
		}
		out = append(out, m)
		last[id] = len(out)
	}
	return out
}

func (c *cache) decode(m *packet) error {
	if m.kind == reference {
		i := int(le.Uint16(m.data))
		if i >= cacheSlots || c.data[i] == nil {
			return errors.New("unknown relay cache reference")
		}
		m.kind = frame
		m.data = c.data[i]
	} else if cacheable(*m) {
		c.add(m.data, digest{})
	}
	return nil
}
