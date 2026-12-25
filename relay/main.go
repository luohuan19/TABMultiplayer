// TABMP game relay for a trusted NetBird network. One server instance
// hosts one party. There is no public listener or arbitrary target mode.
package main

import (
	"context"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"net"
	"net/netip"
	"os"
	"os/signal"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
)

const (
	gamePort = 27077
	linkPort = 27078
)

var shared = netip.MustParsePrefix("100.64.0.0/10")

func privateIP(s string) (netip.Addr, error) {
	ip, err := netip.ParseAddr(strings.TrimSpace(s))
	if err != nil || !ip.Is4() || !(ip.IsLoopback() || ip.IsPrivate() || shared.Contains(ip)) {
		return netip.Addr{}, fmt.Errorf("expected a NetBird private IPv4 address, got %q", s)
	}
	return ip, nil
}

func address(ip netip.Addr, port int) string {
	return net.JoinHostPort(ip.String(), strconv.Itoa(port))
}

type server struct {
	hostIP           netip.Addr
	anyPlayerCanHost bool
	players          map[netip.Addr]string
	syncInputs       bool
	playerPort       int
	mu               sync.Mutex
	current          *room
}

func newServer(host, players string) (*server, error) {
	s := &server{players: make(map[netip.Addr]string), anyPlayerCanHost: host == "players"}
	if !s.anyPlayerCanHost {
		ip, err := privateIP(host)
		if err != nil {
			return nil, err
		}
		s.hostIP = ip
	}
	for i, value := range strings.Split(players, ",") {
		p, err := privateIP(value)
		if err != nil {
			return nil, err
		}
		if s.players[p] != "" {
			return nil, fmt.Errorf("duplicate player address %v", p)
		}
		s.players[p] = peerLabel(i)
	}
	return s, nil
}

// In group mode the first allowed player to complete the link handshake
// hosts this room. The serialized accept loop keeps the slot exclusive.
func (s *server) mayHost(ip netip.Addr) bool {
	if s.anyPlayerCanHost {
		return s.players[ip] != ""
	}
	return ip == s.hostIP
}

func remote(conn net.Conn) netip.Addr {
	return conn.RemoteAddr().(*net.TCPAddr).AddrPort().Addr().Unmap()
}

func (s *server) acceptHosts(l net.Listener) error {
	for {
		conn, err := l.Accept()
		if err != nil {
			return err
		}
		if !s.mayHost(remote(conn)) {
			conn.Close()
			continue
		}
		s.mu.Lock()
		busy := s.current != nil
		s.mu.Unlock()
		if !s.acceptLink(conn, busy) {
			conn.Close()
			continue
		}
		r := newRoom(conn, "")
		if s.syncInputs {
			r.clock = &frameSync{stats: &r.stats}
		}
		s.mu.Lock()
		s.current = r
		s.mu.Unlock()
		log.Print("Host link ready")
		go func() {
			err := r.run()
			s.mu.Lock()
			s.current = nil
			s.mu.Unlock()
			log.Printf("Host link closed (%v). Waiting for reconnect.", err)
		}()
	}
}

func (s *server) acceptPlayers(l net.Listener) error {
	for {
		conn, err := l.Accept()
		if err != nil {
			return err
		}
		name := s.players[remote(conn)]
		s.mu.Lock()
		r := s.current
		s.mu.Unlock()
		if name == "" || r == nil {
			conn.Close()
			continue
		}
		r.add(conn, 0, name)
	}
}

func (s *server) serve(ctx context.Context, hosts, players net.Listener) error {
	s.playerPort = players.Addr().(*net.TCPAddr).Port
	defer hosts.Close()
	defer players.Close()
	defer func() {
		s.mu.Lock()
		defer s.mu.Unlock()
		if s.current != nil {
			s.current.close()
		}
	}()
	errs := make(chan error, 2)
	go func() { errs <- s.acceptHosts(hosts) }()
	go func() { errs <- s.acceptPlayers(players) }()
	select {
	case <-ctx.Done():
		return nil
	case err := <-errs:
		return err
	}
}

func bridge(ctx context.Context, addr string, port int, status io.Writer) {
	local := net.JoinHostPort("127.0.0.1", strconv.Itoa(port))
	d := net.Dialer{Timeout: 5 * time.Second}
	for ctx.Err() == nil {
		start := time.Now()
		conn, err := d.DialContext(ctx, "tcp4", addr)
		if err == nil {
			stop := context.AfterFunc(ctx, func() { conn.Close() })
			if err = identify(conn); err == nil {
				if status != nil {
					fmt.Fprintf(status, "READY %d\n", time.Since(start).Milliseconds())
				} else {
					log.Printf("Relay connected. Host in TABMP on port %d and keep this window open.", port)
				}
				err = newRoom(conn, local).run()
			}
			stop()
			conn.Close()
		}
		if ctx.Err() != nil {
			return
		}
		if status != nil {
			fmt.Fprintln(status, "RETRY")
		} else {
			log.Printf("Host link to %s unavailable (%v), retrying in 3s", addr, err)
		}
		select {
		case <-ctx.Done():
			return
		case <-time.After(3 * time.Second):
		}
	}
}

// The mod owns the write end. EOF also stops a detached helper after a game crash.
func managedHost(ctx context.Context, addr string, port int, owner io.Reader, status io.Writer) {
	ctx, cancel := context.WithCancel(ctx)
	defer cancel()
	go func() {
		io.Copy(io.Discard, owner)
		cancel()
	}()
	bridge(ctx, addr, port, status)
}

func run(ctx context.Context, args []string) error {
	if len(args) == 0 && runtime.GOOS == "windows" {
		fmt.Print("Shanghai relay NetBird IPv4: ")
		var ip string
		if _, err := fmt.Scanln(&ip); err != nil {
			return err
		}
		args = []string{"host", "-server", ip}
	}
	if len(args) == 0 || (args[0] != "server" && args[0] != "host") {
		return errors.New("usage: tabmp-relay server -bind IP -host-ip IP|players -players IP,IP,... | tabmp-relay host -server IP")
	}
	flags := flag.NewFlagSet(args[0], flag.ContinueOnError)
	game := flags.Int("game-port", gamePort, "TABMP port (on this machine)")
	link := flags.Int("link-port", linkPort, "server port for the host connection")
	var bind, host, players, target string
	var syncInputs, managed bool
	if args[0] == "server" {
		flags.BoolVar(&syncInputs, "sync", false, "coordinate confirmed idle inputs for TABMP 0.20.2 parties")
		flags.StringVar(&bind, "bind", "", "server NetBird IPv4")
		flags.StringVar(&host, "host-ip", "", "host NetBird IPv4, or \"players\" to let any listed player host")
		flags.StringVar(&players, "players", "", "allowed joiners' NetBird IPv4 addresses, comma separated")
	} else {
		flags.StringVar(&target, "server", "", "server NetBird IPv4")
		flags.BoolVar(&managed, "managed", false, "report link status to the mod and exit on stdin EOF")
	}
	if err := flags.Parse(args[1:]); err != nil {
		return err
	}
	if flags.NArg() != 0 || *game <= 0 || *game > 65535 || *link <= 0 || *link > 65535 {
		return errors.New("unexpected arguments or invalid port")
	}
	if args[0] == "host" {
		ip, err := privateIP(target)
		if err != nil {
			return err
		}
		if managed {
			managedHost(ctx, address(ip, *link), *game, os.Stdin, os.Stdout)
		} else {
			bridge(ctx, address(ip, *link), *game, nil)
		}
		return nil
	}
	s, err := newServer(host, players)
	if err != nil {
		return err
	}
	s.syncInputs = syncInputs
	ip, err := privateIP(bind)
	if err != nil {
		return err
	}
	hosts, err := net.Listen("tcp4", address(ip, *link))
	if err != nil {
		return err
	}
	guests, err := net.Listen("tcp4", address(ip, *game))
	if err != nil {
		hosts.Close()
		return err
	}
	log.Printf("TABMP relay listening: join %s | host link %s | %d allowed player addresses | sync=%t | any-player-host=%t", guests.Addr(), hosts.Addr(), len(s.players), s.syncInputs, s.anyPlayerCanHost)
	return s.serve(ctx, hosts, guests)
}

func main() {
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	if err := run(ctx, os.Args[1:]); err != nil && !errors.Is(err, flag.ErrHelp) {
		log.Fatal(err)
	}
}
