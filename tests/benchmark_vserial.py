#!/usr/bin/env python3
"""
VSerial 虚拟串口端到端性能基准压测脚本（吞吐量 + 往返延迟分位数）
依赖: pip install pyserial
示例: python tests/benchmark_vserial.py --portA COM10 --portB COM11 --bytes 1048576 --chunk 4096 --ping-count 200
"""

import argparse
import statistics
import threading
import time
import serial


def run_throughput_test(port_a: serial.Serial, port_b: serial.Serial, total_bytes: int, chunk_size: int) -> None:
    payload = bytes(range(256)) * ((chunk_size // 256) + 1)
    payload = payload[:chunk_size]

    received = 0
    done_event = threading.Event()
    errors = []

    def reader() -> None:
        nonlocal received
        try:
            while received < total_bytes:
                remain = total_bytes - received
                data = port_b.read(min(chunk_size, remain))
                if not data:
                    errors.append(f"读取超时，已收到 {received}/{total_bytes} 字节")
                    break
                received += len(data)
        except Exception as exc:
            errors.append(str(exc))
        finally:
            done_event.set()

    port_a.reset_input_buffer()
    port_b.reset_input_buffer()

    t = threading.Thread(target=reader, daemon=True)
    t.start()

    sent = 0
    start = time.perf_counter()
    while sent < total_bytes:
        size = min(chunk_size, total_bytes - sent)
        port_a.write(payload[:size])
        sent += size

    done_event.wait(timeout=30.0)
    elapsed = time.perf_counter() - start
    t.join(timeout=2.0)

    if errors:
        print(f"[吞吐测试异常] {'; '.join(errors)}")
        return

    kbps = (received / 1024.0) / elapsed
    mbps = kbps / 1024.0
    print(f"[吞吐测试] {received} bytes / {elapsed:.3f}s  =>  {kbps:.1f} KB/s ({mbps:.2f} MB/s)")


def run_latency_test(port_a: serial.Serial, port_b: serial.Serial, ping_count: int) -> None:
    rtts_ms = []
    port_a.reset_input_buffer()
    port_b.reset_input_buffer()

    stop_echo = threading.Event()

    def echo_server() -> None:
        while not stop_echo.is_set():
            data = port_b.read(64)
            if data:
                port_b.write(data)

    t = threading.Thread(target=echo_server, daemon=True)
    t.start()

    packet = b"VSERIAL_PING_0123"
    for _ in range(ping_count):
        start = time.perf_counter()
        port_a.write(packet)
        resp = port_a.read(len(packet))
        elapsed_ms = (time.perf_counter() - start) * 1000.0
        if resp == packet:
            rtts_ms.append(elapsed_ms)

    stop_echo.set()
    t.join(timeout=2.0)

    if not rtts_ms:
        print("[延迟测试失败] 未收到有效回环响应。")
        return

    rtts_ms.sort()
    p50 = statistics.median(rtts_ms)
    p95 = rtts_ms[min(len(rtts_ms) - 1, int(len(rtts_ms) * 0.95))]
    p99 = rtts_ms[min(len(rtts_ms) - 1, int(len(rtts_ms) * 0.99))]
    print(
        f"[往返延迟] samples={len(rtts_ms)}/{ping_count}  "
        f"min={rtts_ms[0]:.3f}ms  p50={p50:.3f}ms  p95={p95:.3f}ms  p99={p99:.3f}ms  max={rtts_ms[-1]:.3f}ms"
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="VSerial 端到端吞吐与延迟基准测试")
    parser.add_argument("--portA", required=True, help="发送端串口名 (如 COM10)")
    parser.add_argument("--portB", required=True, help="接收端串口名 (如 COM11)")
    parser.add_argument("--baud", type=int, default=115200, help="波特率 (默认 115200)")
    parser.add_argument("--bytes", type=int, default=1048576, help="吞吐测试总字节数 (默认 1MB)")
    parser.add_argument("--chunk", type=int, default=4096, help="单次分块大小 (默认 4096)")
    parser.add_argument("--ping-count", type=int, default=200, help="延迟测试往返次数 (默认 200)")
    args = parser.parse_args()

    with serial.Serial(args.portA, args.baud, timeout=1.0, write_timeout=5.0) as pa, \
         serial.Serial(args.portB, args.baud, timeout=0.5, write_timeout=5.0) as pb:
        print(f"开始压测 {args.portA} <-> {args.portB} @ {args.baud} bps ...")
        run_throughput_test(pa, pb, args.bytes, args.chunk)
        run_latency_test(pa, pb, args.ping_count)


if __name__ == "__main__":
    main()
