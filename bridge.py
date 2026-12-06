"""LP-100A serial polling and read-only LAN endpoint."""
import math
import os
import threading
import time
import xml.etree.ElementTree as ET
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import serial


class Meter:
    def __init__(self):
        self.last_swr = self.peak = self.held_peak = 0.0

    def decode(self, frame, device, reset_swr=False):
        power, impedance, phase, alarm, _, _, mode, dbm, swr = frame.decode("ascii").strip().split(",")
        power, swr = float(power), float(swr)
        idle = power == 0 and swr == 1
        z, angle, level = (0, 0, 0) if idle else map(float, (impedance, phase, dbm))
        if not all(map(math.isfinite, (power, swr, z, angle, level))) or power < 0 or swr < 1:
            raise ValueError("Invalid meter value")
        alarm_value = {1: 1.5, 2: 2, 3: 2.5, 4: 3}.get(int(alarm), 999)
        mode = int(mode.strip() or 0)
        reflected = power * ((swr - 1) / (swr + 1)) ** 2
        if swr > 1:
            self.last_swr = swr
        if idle and self.peak:
            self.held_peak, self.peak = self.peak, 0
        self.peak = max(self.peak, power)
        values = dict(fwdpwr=power, refpwr=reflected,
                      swr=(0 if reset_swr else self.last_swr) if idle else swr,
                      z=z, phase=angle, dbm=level, r=z * math.cos(math.radians(angle)),
                      x=z * math.sin(math.radians(angle)), peakpwr=self.held_peak,
                      livepeak=self.peak)
        root = ET.Element("LP100A")
        for key, value in values.items():
            ET.SubElement(root, key).text = f"{value:.2f}"
        for key, value in dict(highswr=str(swr > alarm_value).lower(), swralarmsetting=alarm_value,
                               powermode=mode, sender="LP100A-Pi", author="N6MUD",
                               comport=device, demomode="False", **{"sw-version": "1.0"}).items():
            ET.SubElement(root, key).text = str(value)
        return ET.tostring(root, encoding="utf-8")


class Snapshot:
    def __init__(self):
        self.lock = threading.Lock()
        self.packet = None
        self.updated = 0

    def publish(self, packet):
        with self.lock:
            self.packet, self.updated = packet, time.monotonic()

    def current(self):
        with self.lock:
            return self.packet if time.monotonic() - self.updated < 2 else None


def poll(snapshot, device, baud, reset):
    while True:
        try:
            with serial.Serial(device, baud, timeout=0.10, write_timeout=1) as port:
                meter = Meter()
                buffer = b""
                while True:
                    start = time.monotonic()
                    port.write(b"P")
                    data = port.read(1)
                    data += port.read(port.in_waiting)
                    frames = (buffer + data).split(b";")
                    buffer = frames.pop()
                    if len(buffer) > 512:
                        buffer = b""
                    for frame in frames:
                        try:
                            packet = meter.decode(frame, device, reset)
                        except (ValueError, OverflowError):
                            continue
                        snapshot.publish(packet)
                    time.sleep(max(0, start + 0.15 - time.monotonic()))
        except (OSError, serial.SerialException) as error:
            snapshot.publish(None)
            print(error, flush=True)
            time.sleep(2)


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != "/meter.xml":
            self.send_error(404)
            return
        packet = self.server.snapshot.current()
        if packet is None:
            self.send_error(503, "Waiting for meter")
            return
        self.send_response(200)
        self.send_header("Content-Type", "application/xml")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(packet)))
        self.end_headers()
        self.wfile.write(packet)

    def log_message(self, *args):
        pass


if __name__ == "__main__":
    snapshot = Snapshot()
    server = ThreadingHTTPServer(("", int(os.getenv("PORT", "8100"))), Handler)
    server.snapshot = snapshot
    settings = (snapshot, os.environ["DEVICE"], int(os.getenv("BAUD", "115200")),
                os.getenv("RESET_SWR") == "1")
    threading.Thread(target=poll, args=settings, daemon=True).start()
    server.serve_forever()

