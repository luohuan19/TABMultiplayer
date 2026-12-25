// The existing TABMP protocol remains on both game-facing sockets. Only
// the single host-to-server link carries the multiplexed relay records.
package main

import (
	"bytes"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"time"
)

const (
	linkMagic        = "TABMP-RELAY/1\n"
	gameMagic        = "TABMP-NET1"
	statusMagic      = "TABMP-STAT"
	maxStreams       = 16       // up to 7 players plus concurrent launcher status checks
	maxFrame         = 64 << 20 // Peer.ReadLoop, excluding the four-byte length
	maxStatus        = 65536
	handshakeTimeout = 10 * time.Second
	linkTimeout      = 45 * time.Second
	writeTimeout     = 30 * time.Second

	// mod/TABMP.LS2/TABMP.Net/MsgType.cs
	begin    = 14
	checksum = 22
	file     = 33
	inputN   = 37
	gameLog  = 42
)

var le = binary.LittleEndian

// Read exactly one message, preserving its length prefix and payload.
func readFrame(r io.Reader, max uint32) ([]byte, error) {
	var prefix [4]byte
	if _, err := io.ReadFull(r, prefix[:]); err != nil {
		return nil, err
	}
	n := le.Uint32(prefix[:])
	if n == 0 || n > max {
		return nil, fmt.Errorf("invalid TABMP frame size %d", n)
	}
	b := make([]byte, 4+int(n))
	copy(b, prefix[:])
	_, err := io.ReadFull(r, b[4:])
	return b, err
}

// Secure.cs authenticates both ends. Relay the original greeting, answer
// and result verbatim, without storing any of them in the broadcast cache.
func (p *peer) handshake() error {
	p.conn.SetReadDeadline(time.Now().Add(handshakeTimeout))
	defer p.conn.SetReadDeadline(time.Time{})
	if !p.room.host {
		b := make([]byte, len(gameMagic)+48)
		if _, err := io.ReadFull(p.conn, b[:len(gameMagic)]); err != nil {
			return err
		}
		switch string(b[:len(gameMagic)]) {
		case statusMagic:
			p.send(raw, b[:len(statusMagic)])
			// Wait for the host's status response and close. The launcher
			// never sends anything else on this connection.
			var end [1]byte
			_, err := io.ReadFull(p.conn, end[:])
			if err == nil {
				return errors.New("data after status query")
			}
			return err
		case gameMagic:
			if _, err := io.ReadFull(p.conn, b[len(gameMagic):]); err != nil {
				return err
			}
			p.send(raw, b)
			return nil
		default:
			return errors.New("unrecognized TABMP request")
		}
	}

	b := make([]byte, len(gameMagic)+17)
	if _, err := io.ReadFull(p.conn, b); err != nil {
		return err
	}
	if !bytes.HasPrefix(b, []byte(gameMagic)) {
		return errors.New("local game did not send a TABMP greeting")
	}
	p.send(raw, b)
	select {
	case status := <-p.query:
		if status {
			reply, err := readFrame(p.conn, maxStatus)
			if err != nil {
				return err
			}
			p.send(raw, reply)
			return io.EOF
		}
	case <-p.done:
		return io.EOF
	case <-time.After(handshakeTimeout):
		return errors.New("no handshake answer")
	}

	reply := make([]byte, 33)
	if _, err := io.ReadFull(p.conn, reply[:1]); err != nil {
		return err
	}
	if reply[0] != 0 {
		p.send(raw, reply[:1])
		return io.EOF
	}
	if _, err := io.ReadFull(p.conn, reply[1:]); err != nil {
		return err
	}
	p.send(raw, reply)
	return nil
}

// The link is ordered. Each record has a kind, destination count, data
// length (uint32 LE), stream ids (uint32 LE), then data. An id belongs
// to one TCP connection and isn't reused when a player reconnects.
const (
	openStream byte = iota + 1
	endStream
	raw
	frame
	reference
	heartbeat
)

type packet struct {
	kind byte
	ids  []uint32
	data []byte
}

func single(kind byte, id uint32, data []byte) packet {
	return packet{kind: kind, ids: []uint32{id}, data: data}
}

func (m packet) writeTo(w io.Writer) error {
	var hdr [6 + 4*maxStreams]byte
	hdr[0], hdr[1] = m.kind, byte(len(m.ids))
	le.PutUint32(hdr[2:], uint32(len(m.data)))
	for i, id := range m.ids {
		le.PutUint32(hdr[6+i*4:], id)
	}
	if _, err := w.Write(hdr[:6+4*len(m.ids)]); err != nil {
		return err
	}
	if len(m.data) != 0 {
		_, err := w.Write(m.data)
		return err
	}
	return nil
}

func readPacket(r io.Reader, receivingAtHost bool) (packet, error) {
	var h [6 + 4*maxStreams]byte
	if _, err := io.ReadFull(r, h[:6]); err != nil {
		return packet{}, err
	}
	kind, count, n := h[0], int(h[1]), le.Uint32(h[2:])
	if kind == heartbeat && count == 0 && n == 0 {
		return packet{kind: heartbeat}, nil
	}
	if count < 1 || count > maxStreams || (count != 1 && (receivingAtHost || (kind != frame && kind != reference))) {
		return packet{}, errors.New("bad relay destinations")
	}
	switch {
	case kind == openStream && receivingAtHost && n == 0:
	case kind == endStream && n == 0:
	case kind == raw && n > 0 && n <= maxStatus+4:
	case kind == frame && n >= 5 && n <= maxFrame+4:
	case kind == reference && !receivingAtHost && n == 2:
	default:
		return packet{}, fmt.Errorf("invalid relay record kind %d length %d", kind, n)
	}
	if _, err := io.ReadFull(r, h[:count*4]); err != nil {
		return packet{}, err
	}
	m := packet{kind: kind, ids: make([]uint32, count), data: make([]byte, n)}
	for i := range m.ids {
		id := le.Uint32(h[i*4:])
		if id == 0 {
			return packet{}, errors.New("zero stream id")
		}
		for _, prev := range m.ids[:i] {
			if prev == id {
				return packet{}, errors.New("duplicate destination")
			}
		}
		m.ids[i] = id
	}
	if _, err := io.ReadFull(r, m.data); err != nil {
		return packet{}, err
	}
	if kind == frame && le.Uint32(m.data) != n-4 {
		return packet{}, errors.New("invalid embedded game frame")
	}
	return m, nil
}

// A launcher can check the host allowlist, server mode and advertised
// player port without registering a room or displacing a connected host.
const checkMagic = "TABMP-CHECK/1\n"

func (s *server) acceptLink(conn net.Conn, busy bool) bool {
	conn.SetDeadline(time.Now().Add(handshakeTimeout))
	defer conn.SetDeadline(time.Time{})
	var b [len(linkMagic)]byte
	if _, err := io.ReadFull(conn, b[:]); err != nil {
		return false
	}
	switch string(b[:]) {
	case checkMagic:
		mode := "RELAY"
		if busy {
			mode = "BUSY"
		} else if s.syncInputs {
			mode = "SYNC"
		}
		fmt.Fprintf(conn, "TABMP/1 %s %d\n", mode, s.playerPort)
	case linkMagic:
		if !busy {
			_, err := io.WriteString(conn, linkMagic)
			return err == nil
		}
	}
	return false
}

func identify(conn net.Conn) error {
	conn.SetDeadline(time.Now().Add(handshakeTimeout))
	defer conn.SetDeadline(time.Time{})
	if _, err := io.WriteString(conn, linkMagic); err != nil {
		return err
	}
	var b [len(linkMagic)]byte
	if _, err := io.ReadFull(conn, b[:]); err != nil {
		return err
	}
	if string(b[:]) != linkMagic {
		return errors.New("wrong TABMP relay protocol")
	}
	return nil
}
