"""Stands between a client and the server. Holds the server's answers to a new client for `delay` seconds, then lets them out in order."""
import selectors, socket, sys, time
listen, target, delay = int(sys.argv[1]), int(sys.argv[2]), float(sys.argv[3])
# Nothing gets through in either direction between these seconds after a client's first packet.
quiet = tuple(map(float, sys.argv[4:6])) or (0, 0)
front = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
front.bind(('0.0.0.0', listen))
loop = selectors.DefaultSelector()
loop.register(front, selectors.EVENT_READ)
clients, by_socket, held = {}, {}, []
names = {4: 'CONTROL', 5: 'ACK', 7: 'RESET_CLIENT', 8: 'RESET_SERVER', 6: 'DATA', 9: 'DATA'}
def note(way, address, data):
    kind = names.get(data[0] >> 3, data[0] >> 3)
    if kind != 'DATA':
        print(f'{time.time():.3f} slot={int(time.time()) // 30} {way} {address[1]} {kind} sid={data[1:9].hex()} {len(data)}', flush=True)
while True:
    wait = max(0, min((at for at, *_ in held), default=time.time() + 1) - time.time())
    for key, _ in loop.select(wait):
        if key.fileobj is front:
            data, address = front.recvfrom(4096)
            if address not in clients:
                back = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                back.connect(('127.0.0.1', target))
                clients[address] = back, time.time()
                by_socket[back] = address
                loop.register(back, selectors.EVENT_READ)
            note('client', address, data)
            if quiet[0] < time.time() - clients[address][1] < quiet[1]: continue
            clients[address][0].send(data)
        else:
            address = by_socket[key.fileobj]
            try: data = key.fileobj.recv(4096)
            except OSError: continue
            note('server', address, data)
            if quiet[0] < time.time() - clients[address][1] < quiet[1]: continue
            held.append((max(time.time(), clients[address][1] + delay), address, data))
    now = time.time()
    while held and held[0][0] <= now:
        _, address, data = held.pop(0)
        front.sendto(data, address)
