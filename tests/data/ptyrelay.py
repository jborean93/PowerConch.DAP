# A terminal for tests: runs the command on a pty, relays stdin to it and
# appends its output to the log file given first, answering the cursor
# position queries a terminal would.
import os
import pty
import select
import struct
import sys

import fcntl
import termios

log_path = sys.argv[1]
pid, fd = pty.fork()
if pid == 0:
    fcntl.ioctl(0, termios.TIOCSWINSZ, struct.pack('HHHH', 40, 160, 0, 0))
    os.environ['TERM'] = 'xterm-256color'
    os.execvp(sys.argv[2], sys.argv[2:])

with open(log_path, 'ab', buffering=0) as log:
    while True:
        r, _, _ = select.select([fd, 0], [], [])
        if fd in r:
            try:
                data = os.read(fd, 65536)
            except OSError:
                break
            if not data:
                break
            if b'\x1b[6n' in data:
                os.write(fd, b'\x1b[1;1R')
            log.write(data)
        if 0 in r:
            data = os.read(0, 65536)
            if not data:
                break
            os.write(fd, data)
