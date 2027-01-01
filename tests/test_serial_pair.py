"""
VSerial 成对虚拟串口自动化互通与流控测试脚本
用法:
    python test_serial_pair.py --portA COM10 --portB COM11
"""

import argparse
import hashlib
import os
import sys
import time

try:
    import serial
except ImportError:
    print("[!] 错误: 未安装 pyserial 模块，请先运行: pip install pyserial")
    sys.exit(1)


def test_text_echo(serA, serB):
    print("\n[测试 1] 文本数据双向收发测试...")
    test_msg_A = b"Hello from Port A! 123456\r\n"
    test_msg_B = b"Hello from Port B! ABCDEF\r\n"

    # A -> B
    serA.write(test_msg_A)
    time.sleep(0.05)
    recv_B = serB.read(serB.in_waiting or len(test_msg_A))
    assert recv_B == test_msg_A, f"A -> B 接收不一致! 期望: {test_msg_A}, 实际: {recv_B}"
    print("  [√] A -> B 文本发送与接收校验成功！")

    # B -> A
    serB.write(test_msg_B)
    time.sleep(0.05)
    recv_A = serA.read(serA.in_waiting or len(test_msg_B))
    assert recv_A == test_msg_B, f"B -> A 接收不一致! 期望: {test_msg_B}, 实际: {recv_A}"
    print("  [√] B -> A 文本发送与接收校验成功！")


def test_burst_buffer(serA, serB, size_kb=32):
    print(f"\n[测试 2] 驱动内置缓冲区突发暂存测试 ({size_kb} KB)...")
    payload = os.urandom(size_kb * 1024)
    expected_md5 = hashlib.md5(payload).hexdigest()

    serA.reset_input_buffer()
    serB.reset_input_buffer()

    start_time = time.time()
    serA.write(payload)

    # 循环读取直到取满
    received = bytearray()
    timeout = 3.0
    recv_start = time.time()
    while len(received) < len(payload) and (time.time() - recv_start < timeout):
        available = serB.in_waiting
        if available > 0:
            received.extend(serB.read(available))
        else:
            time.sleep(0.005)

    duration = time.time() - start_time
    actual_md5 = hashlib.md5(received).hexdigest()

    assert len(received) == len(payload), f"数据长度不符! 发送: {len(payload)}, 接收: {len(received)}"
    assert actual_md5 == expected_md5, f"MD5 校验失败! 发送: {expected_md5}, 接收: {actual_md5}"

    speed_mb = (len(payload) / (1024 * 1024)) / duration
    print(f"  [√] {size_kb} KB 突发暂存传输成功！MD5 一致: {actual_md5}")
    print(f"      传输耗时: {duration * 1000:.2f} ms，传输速率: {speed_mb:.2f} MB/s")


def test_streaming_transfer(serA, serB, size_mb=1):
    import threading

    total_bytes = size_mb * 1024 * 1024
    chunk_size = 4096

    # 1. A -> B 传输
    print(f"\n[测试 3.1] A -> B 单向流式传输 ({size_mb} MB)...")
    payload_A = os.urandom(total_bytes)
    md5_A = hashlib.md5(payload_A).hexdigest()
    serA.reset_input_buffer()
    serB.reset_input_buffer()

    recvd_B = bytearray()
    def recv_worker_B():
        while len(recvd_B) < total_bytes:
            chunk = serB.read(min(8192, total_bytes - len(recvd_B)))
            if chunk:
                recvd_B.extend(chunk)
            else:
                break

    t_b = threading.Thread(target=recv_worker_B)
    t_b.start()
    t0 = time.time()
    for i in range(0, total_bytes, chunk_size):
        serA.write(payload_A[i:i + chunk_size])
        time.sleep(0.0002)
    t_b.join(10.0)
    dur_A = time.time() - t0
    assert len(recvd_B) == total_bytes, f"A->B 长度不符! 发送: {total_bytes}, 接收: {len(recvd_B)}"
    assert hashlib.md5(recvd_B).hexdigest() == md5_A, "A->B MD5 校验失败!"
    print(f"  [√] A -> B 传输成功！耗时: {dur_A * 1000:.2f} ms，速率: {(total_bytes / (1024 * 1024)) / dur_A:.2f} MB/s")

    # 2. B -> A 传输
    print(f"\n[测试 3.2] B -> A 单向流式传输 ({size_mb} MB)...")
    payload_B = os.urandom(total_bytes)
    md5_B = hashlib.md5(payload_B).hexdigest()
    serA.reset_input_buffer()
    serB.reset_input_buffer()

    recvd_A = bytearray()
    def recv_worker_A():
        while len(recvd_A) < total_bytes:
            chunk = serA.read(min(8192, total_bytes - len(recvd_A)))
            if chunk:
                recvd_A.extend(chunk)
            else:
                break

    t_a = threading.Thread(target=recv_worker_A)
    t_a.start()
    t0 = time.time()
    for i in range(0, total_bytes, chunk_size):
        serB.write(payload_B[i:i + chunk_size])
        time.sleep(0.0002)
    t_a.join(10.0)
    dur_B = time.time() - t0
    assert len(recvd_A) == total_bytes, f"B->A 长度不符! 发送: {total_bytes}, 接收: {len(recvd_A)}"
    assert hashlib.md5(recvd_A).hexdigest() == md5_B, "B->A MD5 校验失败!"
    print(f"  [√] B -> A 传输成功！耗时: {dur_B * 1000:.2f} ms，速率: {(total_bytes / (1024 * 1024)) / dur_B:.2f} MB/s")

    # 3. A <--> B 同时双向全双工对飙传输
    print(f"\n[测试 3.3] A <--> B 双向同时全双工高吞吐对飙传输 ({size_mb} MB x 2)...")
    payload_AB = os.urandom(total_bytes)
    payload_BA = os.urandom(total_bytes)
    md5_AB = hashlib.md5(payload_AB).hexdigest()
    md5_BA = hashlib.md5(payload_BA).hexdigest()
    serA.reset_input_buffer()
    serB.reset_input_buffer()

    res_B = bytearray()
    res_A = bytearray()

    def worker_read_B():
        while len(res_B) < total_bytes:
            chunk = serB.read(min(8192, total_bytes - len(res_B)))
            if chunk: res_B.extend(chunk)
            else: break

    def worker_read_A():
        while len(res_A) < total_bytes:
            chunk = serA.read(min(8192, total_bytes - len(res_A)))
            if chunk: res_A.extend(chunk)
            else: break

    def worker_send_A():
        for i in range(0, total_bytes, chunk_size):
            serA.write(payload_AB[i:i + chunk_size])
            time.sleep(0.0002)

    def worker_send_B():
        for i in range(0, total_bytes, chunk_size):
            serB.write(payload_BA[i:i + chunk_size])
            time.sleep(0.0002)

    threads = [
        threading.Thread(target=worker_read_B),
        threading.Thread(target=worker_read_A),
        threading.Thread(target=worker_send_A),
        threading.Thread(target=worker_send_B),
    ]

    t0 = time.time()
    for t in threads:
        t.start()
    for t in threads:
        t.join(15.0)
    dur_full = time.time() - t0

    assert len(res_B) == total_bytes, f"全双工 A->B 接收长度不符: {len(res_B)}"
    assert len(res_A) == total_bytes, f"全双工 B->A 接收长度不符: {len(res_A)}"
    assert hashlib.md5(res_B).hexdigest() == md5_AB, "全双工 A->B MD5 错误!"
    assert hashlib.md5(res_A).hexdigest() == md5_BA, "全双工 B->A MD5 错误!"

    total_mb = (total_bytes * 2) / (1024 * 1024)
    print(f"  [√] A <--> B 同时双向全双工传输成功！总传输: {total_mb:.1f} MB")
    print(f"      总耗时: {dur_full * 1000:.2f} ms，双向合计吞吐率: {total_mb / dur_full:.2f} MB/s")



def test_modem_signals(serA, serB):
    print("\n[测试 4] Null-Modem 控制线联锁状态映射测试 (RTS <-> CTS, DTR <-> DSR)...")

    # 1. 测试 RTS -> CTS
    serA.rts = True
    time.sleep(0.05)
    cts_B = serB.cts
    print(f"  A(RTS=True)  ==> B(CTS={cts_B})")

    serA.rts = False
    time.sleep(0.05)
    cts_B = serB.cts
    print(f"  A(RTS=False) ==> B(CTS={cts_B})")

    # 2. 测试 DTR -> DSR
    serA.dtr = True
    time.sleep(0.05)
    dsr_B = serB.dsr
    print(f"  A(DTR=True)  ==> B(DSR={dsr_B})")

    serA.dtr = False
    time.sleep(0.05)
    dsr_B = serB.dsr
    print(f"  A(DTR=False) ==> B(DSR={dsr_B})")

    print("  [√] 控制线状态联锁测试完成！")


def test_flow_control_and_backpressure(serA, serB):
    import threading

    print("\n[测试 5] 硬件/软件流控阻塞与超 128KB 写背压测试...")

    orig_rtscts_a = serA.rtscts
    orig_xonxoff_a = serA.xonxoff
    orig_write_timeout_a = serA.write_timeout

    try:
        serA.reset_input_buffer()
        serB.reset_input_buffer()

        # 5.1 RTS/CTS 硬件流控阻塞与恢复
        serA.xonxoff = False
        serA.rtscts = True
        serA.write_timeout = 0.25
        serB.rts = False
        time.sleep(0.05)

        blocked = False
        try:
            serA.write(b"CTS_HOLD_TEST")
        except serial.SerialTimeoutException:
            blocked = True
        assert blocked, "RTS/CTS 流控未生效：对端拉低 RTS 后写入未发生阻塞超时！"

        # 拉高对端 RTS 后应恢复发送并完整收到数据
        serA.write_timeout = 1.0
        serB.rts = True
        time.sleep(0.05)
        serA.write(b"CTS_OK")
        time.sleep(0.05)
        data = serB.read(serB.in_waiting or 64)
        assert b"CTS_OK" in data, f"RTS/CTS 恢复后未收到期望数据，实际: {data}"
        print("  [√] RTS/CTS 硬件流控阻塞与恢复校验成功！")

        # 5.2 XON/XOFF 软件流控阻塞与恢复
        serA.rtscts = False
        serA.xonxoff = True
        serA.reset_input_buffer()
        serB.reset_input_buffer()
        serA.write_timeout = 0.25

        serB.write(b"\x13")  # XOFF
        time.sleep(0.05)

        xoff_blocked = False
        try:
            serA.write(b"XOFF_HOLD_TEST")
        except serial.SerialTimeoutException:
            xoff_blocked = True
        assert xoff_blocked, "XON/XOFF 流控未生效：对端发送 XOFF 后写入未发生阻塞超时！"

        serA.write_timeout = 1.0
        serB.write(b"\x11")  # XON
        time.sleep(0.05)
        serA.write(b"XON_OK")
        time.sleep(0.05)
        data = serB.read(serB.in_waiting or 64)
        assert b"XON_OK" in data, f"XON/XOFF 恢复后未收到期望数据，实际: {data}"
        print("  [√] XON/XOFF 软件流控阻塞与恢复校验成功！")

        # 5.3 超 128KB 写背压零丢包测试
        serA.xonxoff = False
        serA.rtscts = False
        serA.write_timeout = 5.0
        serA.reset_input_buffer()
        serB.reset_input_buffer()

        payload_size = 256 * 1024
        payload = os.urandom(payload_size)
        expected_md5 = hashlib.md5(payload).hexdigest()
        received = bytearray()

        def reader():
            deadline = time.time() + 5.0
            while len(received) < payload_size and time.time() < deadline:
                chunk = serB.read(min(8192, payload_size - len(received)))
                if chunk:
                    received.extend(chunk)

        t = threading.Thread(target=reader)
        t.start()
        serA.write(payload)
        t.join(6.0)

        assert len(received) == payload_size, f"写背压丢包！发送: {payload_size}, 接收: {len(received)}"
        assert hashlib.md5(received).hexdigest() == expected_md5, "写背压 256KB 数据 MD5 校验失败！"
        print("  [√] 256 KB 超缓冲写背压零丢包校验成功！")

        # 5.4 双端同时以 rtscts=True 打开时应自动拉高 RTS/CTS 并可直接双向收发
        port_a_name = serA.port
        port_b_name = serB.port
        baud = serA.baudrate
        serA.close()
        serB.close()
        time.sleep(0.05)

        dualA = serial.Serial(port_a_name, baud, rtscts=True, timeout=1.0, write_timeout=1.0)
        dualB = serial.Serial(port_b_name, baud, rtscts=True, timeout=1.0, write_timeout=1.0)
        try:
            time.sleep(0.05)
            assert dualA.cts and dualB.cts, f"双端开启硬件流控后 CTS 未自动拉高: A.cts={dualA.cts}, B.cts={dualB.cts}"
            dualA.write(b"DUAL_HW_A2B")
            dualB.write(b"DUAL_HW_B2A")
            time.sleep(0.05)
            assert dualB.read(dualB.in_waiting or 32) == b"DUAL_HW_A2B", "双端硬件流控 A->B 接收不一致！"
            assert dualA.read(dualA.in_waiting or 32) == b"DUAL_HW_B2A", "双端硬件流控 B->A 接收不一致！"
            print("  [√] 双端同时开启硬件流控自动就绪与双向收发校验成功！")
        finally:
            dualA.close()
            dualB.close()

        # 5.5 Break 信号暂停发送与对端 CE_BREAK (0x10) 错误标志检测
        import ctypes
        from ctypes import wintypes

        class COMSTAT(ctypes.Structure):
            _fields_ = [("flags", wintypes.DWORD), ("cbInQue", wintypes.DWORD), ("cbOutQue", wintypes.DWORD)]

        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        brkA = serial.Serial(port_a_name, baud, timeout=1.0, write_timeout=0.25)
        brkB = serial.Serial(port_b_name, baud, timeout=1.0, write_timeout=1.0)
        try:
            # 先清一次对端历史错误
            init_errs = wintypes.DWORD()
            init_stat = COMSTAT()
            k32.ClearCommError(int(brkB._port_handle), ctypes.byref(init_errs), ctypes.byref(init_stat))

            # 开启 Break：发送端应阻塞超时，接收端应收到 CE_BREAK (0x0010) 且读后清零
            brkA.break_condition = True
            time.sleep(0.05)

            break_blocked = False
            try:
                brkA.write(b"BREAK_HOLD_TEST")
            except serial.SerialTimeoutException:
                break_blocked = True
            assert break_blocked, "Break 未生效：打开 Break 后写入未发生阻塞超时！"

            rx_errs = wintypes.DWORD()
            rx_stat = COMSTAT()
            assert k32.ClearCommError(int(brkB._port_handle), ctypes.byref(rx_errs), ctypes.byref(rx_stat)), "ClearCommError 调用失败！"
            assert (rx_errs.value & 0x0010) != 0, f"对端未收到 CE_BREAK 错误标志，Errors=0x{rx_errs.value:x}"

            # 再次读取应已清零
            k32.ClearCommError(int(brkB._port_handle), ctypes.byref(rx_errs), ctypes.byref(rx_stat))
            assert (rx_errs.value & 0x0010) == 0, f"CE_BREAK 读后未清零，Errors=0x{rx_errs.value:x}"

            # 关闭 Break：应恢复正常发送并完整接收
            brkA.write_timeout = 1.0
            brkA.break_condition = False
            time.sleep(0.05)
            brkA.write(b"BREAK_OK")
            time.sleep(0.05)
            data = brkB.read(brkB.in_waiting or 32)
            assert b"BREAK_OK" in data, f"Break 释放后未收到期望数据，实际: {data}"
            print("  [√] Break 暂停发送、CE_BREAK 上报读后清零及恢复发送校验成功！")
        finally:
            brkA.break_condition = False
            brkA.close()
            brkB.close()
    finally:
        if not serA.is_open:
            serA.open()
        if not serB.is_open:
            serB.open()
        serA.rtscts = orig_rtscts_a
        serA.xonxoff = orig_xonxoff_a
        serA.write_timeout = orig_write_timeout_a


def test_monitor_and_baud_emulation(port_a, port_b):
    import ctypes
    from ctypes import wintypes

    print("\n[测试 6] 只读监控子路径 (\\monitor) 与波特率仿真限速测试...")

    IOCTL_VSERIAL_GET_PORT_METRICS = 0x001B2004
    IOCTL_VSERIAL_SET_EMULATE_BAUD = 0x001B2008
    GENERIC_READ_WRITE = 0xC0000000
    FILE_SHARE_RW = 0x3
    OPEN_EXISTING = 3
    INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value

    class VSERIAL_PORT_METRICS(ctypes.Structure):
        _fields_ = [
            ("StructSize", wintypes.DWORD),
            ("IsOpen", wintypes.DWORD),
            ("BaudRate", wintypes.DWORD),
            ("ModemControl", wintypes.DWORD),
            ("ModemStatus", wintypes.DWORD),
            ("HoldReasons", wintypes.DWORD),
            ("RxQueueUsed", wintypes.DWORD),
            ("PendingWrites", wintypes.DWORD),
            ("EmulateBaudRate", wintypes.DWORD),
            ("IsBreakOn", wintypes.DWORD),
            ("WordLength", ctypes.c_ubyte),
            ("Parity", ctypes.c_ubyte),
            ("StopBits", ctypes.c_ubyte),
            ("Reserved", ctypes.c_ubyte),
            ("Reserved2", wintypes.DWORD),
            ("RxBytesTotal", ctypes.c_ulonglong),
            ("TxBytesTotal", ctypes.c_ulonglong),
        ]

    k32 = ctypes.WinDLL("kernel32", use_last_error=True)

    # 1. 在端口空闲时确认监控可见 IsOpen=0，再打开端口确认并发监控 IsOpen=1 且字节计数准确
    mon_a = k32.CreateFileW(f"\\\\.\\{port_a}\\monitor", GENERIC_READ_WRITE, FILE_SHARE_RW, None, OPEN_EXISTING, 0x80, None)
    assert mon_a != INVALID_HANDLE_VALUE and mon_a != -1, f"打开监控子路径失败 (err={ctypes.get_last_error()})，请确认已安装最新驱动！"

    try:
        returned = wintypes.DWORD()
        m0 = VSERIAL_PORT_METRICS()
        ok = k32.DeviceIoControl(mon_a, IOCTL_VSERIAL_GET_PORT_METRICS, None, 0, ctypes.byref(m0), ctypes.sizeof(m0), ctypes.byref(returned), None)
        assert ok and returned.value == ctypes.sizeof(VSERIAL_PORT_METRICS), f"查询监控指标失败 err={ctypes.get_last_error()}"
        assert m0.IsOpen == 0, f"期望空闲时 IsOpen=0，实际={m0.IsOpen}"

        sA = serial.Serial(port_a, 9600, timeout=2.0, write_timeout=3.0)
        sB = serial.Serial(port_b, 9600, timeout=2.0, write_timeout=3.0)
        try:
            m1 = VSERIAL_PORT_METRICS()
            ok = k32.DeviceIoControl(mon_a, IOCTL_VSERIAL_GET_PORT_METRICS, None, 0, ctypes.byref(m1), ctypes.sizeof(m1), ctypes.byref(returned), None)
            assert ok and m1.IsOpen == 1, f"独占打开后期望监控 IsOpen=1，实际={m1.IsOpen}"
            base_tx = m1.TxBytesTotal

            # 2. 动态开启 9600 bps 严格波特率仿真限速并验证 512 字节耗时 (>= 0.35s)
            enable = wintypes.DWORD(1)
            ok = k32.DeviceIoControl(mon_a, IOCTL_VSERIAL_SET_EMULATE_BAUD, ctypes.byref(enable), 4, None, 0, ctypes.byref(returned), None)
            assert ok, f"开启波特率限速失败 err={ctypes.get_last_error()}"

            payload = b"P" * 512
            t0 = time.time()
            sA.write(payload)
            elapsed = time.time() - t0
            assert elapsed >= 0.35, f"9600 bps 发送 512B 过快，限速未生效！耗时: {elapsed:.3f}s"

            received = sB.read(len(payload))
            assert received == payload, f"波特率限速传输数据不完整！收到 {len(received)} 字节"

            m2 = VSERIAL_PORT_METRICS()
            ok = k32.DeviceIoControl(mon_a, IOCTL_VSERIAL_GET_PORT_METRICS, None, 0, ctypes.byref(m2), ctypes.sizeof(m2), ctypes.byref(returned), None)
            assert ok and (m2.TxBytesTotal - base_tx) >= 512, "监控 TX 字节计数增量异常！"
            print(f"  [√] 监控并发查询与 9600 bps 限速校验成功！512B 耗时: {elapsed * 1000:.1f} ms")
        finally:
            disable = wintypes.DWORD(0)
            k32.DeviceIoControl(mon_a, IOCTL_VSERIAL_SET_EMULATE_BAUD, ctypes.byref(disable), 4, None, 0, ctypes.byref(returned), None)
            sA.close()
            sB.close()
    finally:
        k32.CloseHandle(mon_a)


def main():
    parser = argparse.ArgumentParser(description="VSerial 虚拟串口对互通测试工具")
    parser.add_argument("--portA", default="COM10", help="端口 A (默认: COM10)")
    parser.add_argument("--portB", default="COM11", help="端口 B (默认: COM11)")
    parser.add_argument("--baud", type=int, default=115200, help="波特率 (默认: 115200)")
    args = parser.parse_args()

    print("=========================================================")
    print(f" 开始测试成对虚拟串口: {args.portA} <==> {args.portB} (波特率: {args.baud})")
    print("=========================================================")

    try:
        serA = serial.Serial(args.portA, args.baud, timeout=1.0)
        serB = serial.Serial(args.portB, args.baud, timeout=1.0)
    except Exception as e:
        print(f"[!] 无法打开串口: {e}")
        print("    请确认已通过命令行创建该串口对，例如:")
        print(f"    vserial pair add --id 1 --portA {args.portA} --portB {args.portB}")
        return 1

    try:
        test_text_echo(serA, serB)
        test_burst_buffer(serA, serB, size_kb=32)
        test_streaming_transfer(serA, serB, size_mb=1)
        test_modem_signals(serA, serB)
        test_flow_control_and_backpressure(serA, serB)
        print("\n=========================================================")
        print(" [√] 基础/流控/背压/Break 测试全部通过！")
        print("=========================================================")
    finally:
        serA.close()
        serB.close()

    test_monitor_and_baud_emulation(args.portA, args.portB)
    print("\n=========================================================")
    print(" [√] 所有测试用例全部通过！虚拟串口对运行完全正常！")
    print("=========================================================")

    return 0


if __name__ == "__main__":
    sys.exit(main())
