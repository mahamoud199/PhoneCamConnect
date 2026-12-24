#!/usr/bin/env python3
"""Protocol and simulator integration tests for PhoneCam Connect."""
import json
import os
import socket
import struct
import sys
import threading
import time
import types

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
sys.path.insert(0, os.path.join(ROOT, "tools"))

import fake_phone  # noqa: E402


def encode_frame(ftype, key, pts_us, seq, payload):
    return (
        struct.pack("<4sBBHqII", b"PCC1", ftype, 1 if key else 0, 0, pts_us, len(payload), seq)
        + payload
    )


def decode_frame(data):
    magic, ftype, flags, _r, pts, length, seq = struct.unpack("<4sBBHqII", data[:24])
    assert magic == b"PCC1", magic
    payload = data[24 : 24 + length]
    assert len(payload) == length
    return ftype, bool(flags & 1), pts, seq, payload


def recv_exact(sock, n):
    out = bytearray()
    while len(out) < n:
        chunk = sock.recv(n - len(out))
        if not chunk:
            raise EOFError("socket closed")
        out.extend(chunk)
    return bytes(out)


def test_frame_roundtrip():
    payload = b"\x00\x00\x00\x01\x67fake-sps"
    f = decode_frame(encode_frame(2, True, 123456, 7, payload))
    assert f == (2, True, 123456, 7, payload), f
    f = decode_frame(encode_frame(1, False, 999, 8, b"x" * 100000))
    assert f[1] is False and len(f[4]) == 100000


def test_schemas_exist_and_parse():
    expected = [
        "hello",
        "hello_ack",
        "get_network_info",
        "network_info",
        "camera_config",
        "camera_control",
        "request_keyframe",
        "stream_start",
        "stream_stop",
        "device_status",
        "pair_request",
        "pair_result",
        "ping",
        "pong",
        "error",
    ]
    for name in expected:
        p = os.path.join(ROOT, "shared", "protocol", "schemas", name + ".schema.json")
        with open(p, encoding="utf-8") as fh:
            schema = json.load(fh)
        assert schema["properties"]["type"]["const"] == name, name


def test_control_messages():
    msgs = [
        {"type": "hello", "version": 2, "client": "PhoneCam Connect Windows", "clientId": "PC-1", "clientName": "PC-1"},
        {"type": "hello_ack", "version": 2, "deviceId": "dev-1", "deviceName": "Pixel", "controlPort": 47811, "videoPort": 47812, "transports": ["wifi", "usb", "bluetooth"]},
        {"type": "get_network_info"},
        {"type": "network_info", "controlPort": 47811, "videoPort": 47812, "bestIp": "192.168.1.42", "addresses": [{"ip": "192.168.1.42", "kind": "wifi", "iface": "wlan0", "priority": 100}]},
        {"type": "pair_request", "clientId": "PC-1", "clientName": "PC-1", "pairingToken": None, "pairingCode": "482910"},
        {"type": "pair_result", "approved": True, "pairingToken": "abc", "deviceId": "dev-1", "deviceName": "Pixel"},
        {"type": "camera_config", "camera": "back", "width": 1280, "height": 720, "fps": 30, "bitrateKbps": 4000, "flash": False},
        {"type": "camera_control", "zoom": 2.0, "exposureEv": 1, "wbMode": "daylight", "afMode": "auto", "triggerFocus": True},
        {"type": "request_keyframe"},
        {"type": "stream_start"},
        {"type": "stream_stop"},
        {"type": "ping", "ts": 12345},
        {"type": "pong", "ts": 12345},
        {"type": "device_status", "streaming": True, "battery": 82, "temperatureC": 35.2, "thermalWarning": False, "droppedFrames": 0},
    ]
    for m in msgs:
        line = json.dumps(m)
        assert json.loads(line)["type"] == m["type"]
        assert "\n" not in line


def test_presets():
    presets = {
        "Low": (640, 480, 15, 800),
        "Standard": (1280, 720, 30, 4000),
        "High": (1920, 1080, 30, 8000),
        "Smooth": (1280, 720, 60, 6000),
    }
    for w, h, fps, kbps in presets.values():
        assert w % 2 == 0 and h % 2 == 0 and fps in (15, 30, 60) and 200 <= kbps <= 30000


def test_fake_phone_end_to_end():
    args = types.SimpleNamespace(
        reject=False,
        no_ffmpeg=True,
        port_offset=200,
        name="Test Phone",
        device_id="test-phone-e2e",
    )
    state = fake_phone.FakePhoneState(args)
    threads = [
        threading.Thread(target=fake_phone.discovery_loop, args=(state,), daemon=True),
        threading.Thread(target=fake_phone.control_loop, args=(state,), daemon=True),
        threading.Thread(target=fake_phone.video_loop, args=(state,), daemon=True),
    ]
    for t in threads:
        t.start()
    time.sleep(0.25)

    try:
        # 0. Unpaired video connection must be rejected
        unauth_vid = socket.create_connection(("127.0.0.1", state.video_port), timeout=2.0)
        unauth_vid.settimeout(1.0)
        assert unauth_vid.recv(24) == b"", "Expected unpaired video socket to close immediately"
        unauth_vid.close()

        # 1. UDP Discovery
        udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        udp.settimeout(2.0)
        udp.sendto(
            json.dumps({"type": "discover", "version": 1, "client": "test", "clientId": "pc1"}).encode(),
            ("127.0.0.1", state.discovery_port),
        )
        raw, _ = udp.recvfrom(2048)
        udp.close()
        ann = json.loads(raw.decode())
        assert ann["type"] == "device_announce"
        assert ann["deviceId"] == "test-phone-e2e"
        assert ann["controlPort"] == state.control_port
        assert ann["videoPort"] == state.video_port

        # 2. Control pairing + config + ping + start
        ctrl = socket.create_connection(("127.0.0.1", state.control_port), timeout=2.0)
        ctrl_f = ctrl.makefile("r", encoding="utf-8")

        def send(obj):
            ctrl.sendall((json.dumps(obj) + "\n").encode("utf-8"))

        send({"type": "hello", "version": 2, "client": "test", "clientId": "pc1", "clientName": "TestPC"})
        ha = json.loads(ctrl_f.readline())
        assert ha["type"] == "hello_ack" and ha["deviceId"] == "test-phone-e2e" and "bluetooth" in ha["transports"]

        # Unpaired get_network_info must be rejected
        send({"type": "get_network_info"})
        err_ni = json.loads(ctrl_f.readline())
        assert err_ni["type"] == "error" and err_ni["code"] == "not_paired"

        send({"type": "pair_request", "clientId": "pc1", "clientName": "TestPC", "pairingToken": None, "pairingCode": "123456"})
        pr = json.loads(ctrl_f.readline())
        assert pr["type"] == "pair_result" and pr["approved"] is True and pr["pairingToken"] and pr["deviceId"] == "test-phone-e2e"

        send({"type": "get_network_info"})
        ni = json.loads(ctrl_f.readline())
        assert ni["type"] == "network_info" and ni["bestIp"] == "127.0.0.1" and len(ni["addresses"]) >= 1

        send({"type": "status"})
        st0 = json.loads(ctrl_f.readline())
        assert st0["type"] == "device_status" and st0["streaming"] is False

        send({"type": "ping", "ts": 987654})
        pong = json.loads(ctrl_f.readline())
        assert pong == {"type": "pong", "ts": 987654}

        send({"type": "camera_config", "camera": "front", "width": 640, "height": 480, "fps": 15, "bitrateKbps": 800, "flash": False})
        st = json.loads(ctrl_f.readline())
        assert st["type"] == "device_status" and st["camera"] == "front" and st["width"] == 640

        send({"type": "camera_control", "zoom": 2.5, "exposureEv": -2, "wbMode": "cloudy", "afMode": "locked"})
        st_ctrl = json.loads(ctrl_f.readline())
        assert st_ctrl["zoom"] == 2.5 and st_ctrl["exposureEv"] == -2 and st_ctrl["wbMode"] == "cloudy" and st_ctrl["afMode"] == "locked"

        # 3. Video framing + request_keyframe
        vid = socket.create_connection(("127.0.0.1", state.video_port), timeout=2.0)
        send({"type": "stream_start"})
        st2 = json.loads(ctrl_f.readline())
        assert st2["streaming"] is True

        hdr = recv_exact(vid, 24)
        magic, ftype, flags, _r, pts, length, seq = struct.unpack("<4sBBHqII", hdr)
        payload = recv_exact(vid, length)
        assert magic == b"PCC1" and ftype == 2 and (flags & 1) == 1 and payload.startswith(b"\x00\x00\x00\x01")

        hdr2 = recv_exact(vid, 24)
        magic2, ftype2, _f2, _r2, _p2, len2, seq2 = struct.unpack("<4sBBHqII", hdr2)
        payload2 = recv_exact(vid, len2)
        assert magic2 == b"PCC1" and ftype2 == 1 and seq2 == seq + 1 and len(payload2) > 0

        send({"type": "request_keyframe"})
        got_resync_cfg = False
        for _ in range(10):
            hk = recv_exact(vid, 24)
            mk, fk, flk, _rk, _pk, lk, _sk = struct.unpack("<4sBBHqII", hk)
            _ = recv_exact(vid, lk)
            assert mk == b"PCC1"
            if fk == 2 and (flk & 1) == 1:
                got_resync_cfg = True
                break
        assert got_resync_cfg, "Expected resync SPS/PPS after request_keyframe"

        send({"type": "stream_stop"})
        st3 = json.loads(ctrl_f.readline())
        assert st3["streaming"] is False
        vid.close()
        ctrl_f.close()
        ctrl.close()
    finally:
        state.stop_all.set()
        for t in threads:
            t.join(timeout=1.5)


def test_fake_phone_rejects_pairing():
    args = types.SimpleNamespace(
        reject=True,
        no_ffmpeg=True,
        port_offset=210,
        name="Reject Phone",
        device_id="test-phone-reject",
    )
    state = fake_phone.FakePhoneState(args)
    t = threading.Thread(target=fake_phone.control_loop, args=(state,), daemon=True)
    t.start()
    time.sleep(0.2)
    try:
        ctrl = socket.create_connection(("127.0.0.1", state.control_port), timeout=2.0)
        ctrl_f = ctrl.makefile("r", encoding="utf-8")
        ctrl.sendall((json.dumps({"type": "pair_request", "clientId": "pc1", "clientName": "PC", "pairingToken": None}) + "\n").encode())
        pr = json.loads(ctrl_f.readline())
        assert pr["type"] == "pair_result" and pr["approved"] is False
        ctrl_f.close()
        ctrl.close()
    finally:
        state.stop_all.set()
        t.join(timeout=1.5)


if __name__ == "__main__":
    for name, fn in sorted(dict(globals()).items()):
        if name.startswith("test_"):
            fn()
            print("PASS", name)
    print("All protocol tests passed.")
