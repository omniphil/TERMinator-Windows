// wmpipe: a tiny SSH client for the TERMinator window tools (RainwireWmHarness live mode and RainwireWmShots).
// It logs in as user with an empty keyboard-interactive answer, asks for a pty of
// cols x rows, and pipes stdin and stdout to the session.
//
//	wmpipe host:port user cols rows
//
// Build it into %TEMP%, where the tools look for it:
//
//	GOOS=windows GOARCH=amd64 go build -o /mnt/c/Users/<you>/AppData/Local/Temp/wmpipe.exe .
package main

import (
	"fmt"
	"io"
	"os"
	"strconv"

	"golang.org/x/crypto/ssh"
)

func main() {
	if len(os.Args) != 5 {
		fmt.Fprintln(os.Stderr, "usage: wmpipe host:port user cols rows")
		os.Exit(2)
	}
	cols, _ := strconv.Atoi(os.Args[3])
	rows, _ := strconv.Atoi(os.Args[4])
	conn, err := ssh.Dial("tcp", os.Args[1], &ssh.ClientConfig{
		User: os.Args[2], ClientVersion: "SSH-2.0-TERMinator_wmpipe",
		Auth: []ssh.AuthMethod{ssh.KeyboardInteractive(func(string, string, []string, []bool) ([]string, error) {
			return nil, nil
		})},
		HostKeyCallback: ssh.InsecureIgnoreHostKey(),
	})
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	sess, err := conn.NewSession()
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	if err := sess.RequestPty("syncterm", rows, cols, ssh.TerminalModes{}); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	in, _ := sess.StdinPipe()
	sess.Stdout = os.Stdout
	if err := sess.Shell(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	go func() {
		io.Copy(in, os.Stdin)
		conn.Close()
	}()
	sess.Wait()
}
