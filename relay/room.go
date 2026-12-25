package main

import (
	"bufio"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"sync"
	"sync/atomic"
	"time"
)

// One room per host link. On the Windows host, the peer sockets go only
// to the local game. On the server they go to the unmodified joiners.
type room struct {
	host      bool
	localGame string
	link      net.Conn
	sendQ     chan packet
	done      chan struct{}
	stop      sync.Once

	mu    sync.Mutex
	next  uint32
	peers map[uint32]*peer
	stats counters
	clock *frameSync // optional, cloud side only
}

func newRoom(link net.Conn, localGame string) *room {
	return &room{
		host: localGame != "", localGame: localGame, link: link,
		sendQ: make(chan packet), done: make(chan struct{}),
		peers: make(map[uint32]*peer),
	}
}

func (r *room) close() {
	r.stop.Do(func() {
		close(r.done)
		r.link.Close()
		r.mu.Lock()
		list := make([]*peer, 0, len(r.peers))
		for _, p := range r.peers {
			list = append(list, p)
		}
		r.mu.Unlock()
		for _, p := range list {
			p.close(false)
		}
	})
}

func (r *room) run() error {
	defer r.close()
	errs := make(chan error, 2)
	go func() { errs <- r.writeLink() }()
	go func() { errs <- r.readLink() }()
	t := time.NewTicker(time.Minute)
	defer t.Stop()
	if !r.host {
		defer r.stats.log()
	}
	for {
		select {
		case err := <-errs:
			return err
		case <-t.C:
			if !r.host {
				r.stats.log()
			}
		}
	}
}

// Backpressure the reading goroutine instead of buffering an unlimited
// amount of game traffic behind a congested host uplink.
func (r *room) send(m packet) {
	select {
	case <-r.done:
	case r.sendQ <- m:
	}
}

func (r *room) writeLink() error {
	var c cache
	w := bufio.NewWriterSize(r.link, 32<<10)
	keep := time.NewTicker(10 * time.Second)
	defer keep.Stop()
	for {
		var m packet
		select {
		case <-r.done:
			return io.EOF
		case m = <-r.sendQ:
		case <-keep.C:
			m = packet{kind: heartbeat}
		}
		batch := []packet{m}
		if r.host && cacheable(m) {
			// Coalesce only messages already waiting on the local sockets.
			// Never sleep on the path of a live tick. Later copies still
			// use the same FIFO reference as before.
			if len(m.data) <= 64<<10 {
				batch = r.batch(batch)
			}
			batch = c.encode(batch)
		}
		r.link.SetWriteDeadline(time.Now().Add(linkTimeout))
		for _, part := range batch {
			if err := part.writeTo(w); err != nil {
				return err
			}
		}
		if err := w.Flush(); err != nil {
			return err
		}
	}
}

func (r *room) batch(list []packet) []packet {
	for len(list) < 128 {
		select {
		case m := <-r.sendQ:
			list = append(list, m)
			if !cacheable(m) || len(m.data) > 64<<10 {
				return list
			}
		case <-r.done:
			return list
		default:
			return list
		}
	}
	return list
}

func (r *room) readLink() error {
	var c cache
	in := bufio.NewReaderSize(r.link, 32<<10)
	for {
		r.link.SetReadDeadline(time.Now().Add(linkTimeout))
		m, err := readPacket(in, r.host)
		if err != nil {
			return err
		}
		switch m.kind {
		case heartbeat:
			continue
		case openStream:
			id := m.ids[0]
			conn, err := net.DialTimeout("tcp4", r.localGame, time.Second)
			if err != nil {
				log.Printf("Local TABMP is not listening at %s. Start the game in Host mode.", r.localGame)
				r.send(single(endStream, id, nil))
				continue
			}
			if !r.add(conn, id, "") {
				r.send(single(endStream, id, nil))
			}
			continue
		}
		if !r.host {
			wireSize := len(m.data)
			literal := m.kind == frame
			if err := c.decode(&m); err != nil {
				return err
			}
			r.stats.observe(m, wireSize+6+4*len(m.ids), literal)
		}
		for _, id := range m.ids {
			r.mu.Lock()
			p := r.peers[id]
			r.mu.Unlock()
			if p != nil {
				p.deliver(m)
			}
		}
	}
}

func (r *room) add(conn net.Conn, id uint32, name string) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	select {
	case <-r.done:
		conn.Close()
		return false
	default:
	}
	if !r.host {
		r.next++
		id = r.next
	}
	if len(r.peers) >= maxStreams || id == 0 || r.peers[id] != nil {
		conn.Close()
		return false
	}
	p := &peer{
		room: r, conn: conn, id: id, name: name,
		out: make(chan packet, 512), query: make(chan bool, 1), done: make(chan struct{}),
	}
	r.peers[id] = p
	go p.writeLoop()
	go p.readLoop()
	return true
}

// Separate, bounded write queues keep one slow joiner from blocking the
// other players. A lagging stream disconnects instead of losing commands.
type peer struct {
	room   *room
	conn   net.Conn
	id     uint32
	name   string
	done   chan struct{}
	query  chan bool
	out    chan packet
	queued atomic.Int64
	trace  comparison
	seat   syncSeat // guarded by room.clock.mu
}

func (p *peer) send(kind byte, b []byte) {
	p.room.send(single(kind, p.id, b))
}

func (p *peer) close(notify bool) {
	r := p.room
	r.mu.Lock()
	if r.peers[p.id] != p {
		r.mu.Unlock()
		return
	}
	delete(r.peers, p.id)
	close(p.done)
	r.mu.Unlock()
	if r.clock != nil {
		r.clock.leave(p)
	}
	p.conn.Close()
	if notify {
		p.send(endStream, nil)
	}
}

func (p *peer) deliver(m packet) {
	if !p.room.host && m.kind == frame {
		p.observe(m.data, true)
	}
	var ok bool
	if p.room.clock != nil && m.kind == frame {
		ok = p.room.clock.fromHost(p, m)
	} else {
		ok = p.offer(m)
	}
	if !ok {
		log.Printf("Stream %d: slow receiver, closing this stream", p.id)
		p.close(true)
	}
}

// Never block under the synchronizer's lock. Normal relay delivery closes
// an overloaded stream. An optional early copy can wait for the original.
func (p *peer) offer(m packet) bool {
	if p.queued.Add(int64(len(m.data))) <= 128<<20 {
		select {
		case p.out <- m:
			return true
		default:
		}
	}
	p.queued.Add(-int64(len(m.data)))
	return false
}

func (p *peer) writeLoop() {
	defer p.close(true)
	for {
		select {
		case <-p.done:
			return
		case m := <-p.out:
			if m.kind == endStream {
				p.close(false)
				return
			}
			if p.room.host && m.kind == raw {
				select {
				case p.query <- string(m.data) == statusMagic:
				default:
					return
				}
			}
			p.conn.SetWriteDeadline(time.Now().Add(writeTimeout))
			if _, err := p.conn.Write(m.data); err != nil {
				return
			}
			p.queued.Add(-int64(len(m.data)))
		}
	}
}

func (p *peer) readLoop() {
	defer p.close(true)
	if !p.room.host {
		p.send(openStream, nil)
	}
	if err := p.handshake(); err != nil {
		if !errors.Is(err, io.EOF) && !errors.Is(err, net.ErrClosed) {
			log.Printf("Stream %d: handshake ended (%v)", p.id, err)
		}
		return
	}
	// Read the prefix and payload of small inputs in one socket read when
	// available. This is read-ahead only, not a minimum packet size.
	in := bufio.NewReaderSize(p.conn, 8192)
	for {
		b, err := readFrame(in, maxFrame)
		if err != nil {
			if !errors.Is(err, io.EOF) && !errors.Is(err, net.ErrClosed) {
				log.Printf("Stream %d: %v", p.id, err)
			}
			return
		}
		if !p.room.host {
			p.observe(b, false)
			if p.room.clock != nil {
				p.room.clock.fromPlayer(p, b)
			}
		}
		p.send(frame, b)
	}
}

func (p *peer) observe(b []byte, fromHost bool) {
	if b[4] == begin && fromHost {
		log.Printf("Game start: %s (stream %d)", p.name, p.id)
	}
	if tick, mismatch := p.trace.check(b, fromHost); mismatch {
		log.Printf("DESYNC: %s (stream %d) first differs from host at tick %d", p.name, p.id, tick)
		p.room.stats.desyncs.Add(1)
	}
}

func peerLabel(i int) string { return fmt.Sprintf("player-list #%d", i+1) }
