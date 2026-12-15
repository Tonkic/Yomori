"""Probe named D3D11 textures as Composition Swapchain buffers without compiling.

By default the writer runs in a separate process in the same Windows session.
For cross-session use, start the reader with --writer-sid SID (or
--prompt-writer-sid), then run its printed command from the script directory in
the target session. --profile product matches Yomori's default 1920x1080 BGRA
textures, device flags, eviction priority and SID ACL. Add --same-session to
launch the writer locally while retaining the same Global namespace and ACL.
That writer must already have access under the unchanged ACL.
The probe reports session IDs and verifies the actual adapter LUID on both
devices. This standalone test does not run WGC or change Yomori settings.
"""
import argparse
import ctypes as ct
from ctypes import wintypes as wt
from contextlib import ExitStack
from getpass import getpass
import re
import subprocess
import sys
import time
import uuid
from pathlib import Path


PTR = ct.c_void_p
OUT = ct.POINTER(PTR)
UINT = ct.c_uint32
HRESULT = ct.c_long
SIZE = 128
PROBE_DEVICE_FLAGS = 0x29
PRODUCT_DEVICE_FLAGS = 0x20  # D3D11_CREATE_DEVICE_BGRA_SUPPORT
MAX_EVICTION_PRIORITY = 0xC8000000  # DXGI_RESOURCE_PRIORITY_MAXIMUM
FRAMES = ((1, 0, 0, 1), (0, 1, 0, 1), (0, 0, 1, 1))
WAIT_TIMEOUT = 258
ACCESS = 0x80000001  # DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE
SHARED_NT = 0x802  # SHARED_NTHANDLE | SHARED
RTV = 0x28  # RENDER_TARGET | SHADER_RESOURCE
BGRA8 = 87
FACTORY = "770AAE78-F26F-4DBA-A829-253C83D1B387"
DEVICE1 = "A04BFB29-08EF-43D6-A49C-A9BDBDCBE686"
DXGI_DEVICE = "54EC77FA-1377-44E6-8C32-88FD5F44C84C"
TEXTURE2D = "6F15AAF2-D208-4E89-9AB4-489535D34F9C"
RESOURCE1 = "30961379-4609-4A41-998E-54FE567EE0C1"
ADAPTER1 = "29038F61-3839-4626-91FD-086879011A05"
PRESENTATION_FACTORY = "8FB37B58-1D74-4F64-A49C-1F97A80A2EC0"
COMPOSITION_DEVICE = "C37EA93A-E7AA-450D-B16F-9746CB0407F3"


class TextureDesc(ct.Structure):
    _fields_ = [(name, UINT) for name in (
        "width", "height", "mips", "layers", "format", "samples", "sample_quality",
        "usage", "bind", "cpu", "misc",
    )]


class Luid(ct.Structure):
    _fields_ = [("low", UINT), ("high", UINT)]


class AdapterDesc(ct.Structure):
    _fields_ = [
        ("description", wt.WCHAR * 128), ("vendor", UINT), ("device", UINT),
        ("subsystem", UINT), ("revision", UINT), ("dedicated_video", ct.c_size_t),
        ("dedicated_system", ct.c_size_t), ("shared_system", ct.c_size_t),
        ("adapter_luid", Luid), ("flags", UINT),
    ]

    @property
    def luid(self):
        return (self.adapter_luid.high << 32) | self.adapter_luid.low


class SecurityAttributes(ct.Structure):
    _fields_ = [("length", UINT), ("descriptor", PTR), ("inherit", wt.BOOL)]


def guid(value):
    return (ct.c_ubyte * 16).from_buffer_copy(uuid.UUID(value).bytes_le)


def api(dll, name, result, *types):
    proc = getattr(ct.WinDLL(dll, use_last_error=True), name)
    proc.restype = result
    proc.argtypes = types
    return proc


def com(obj, slot, result, types, *args):
    table = ct.cast(obj, ct.POINTER(ct.POINTER(PTR))).contents
    return ct.WINFUNCTYPE(result, PTR, *types)(table[slot])(obj, *args)


def check(label, result):
    if result < 0:
        raise OSError(f"{label}: HRESULT 0x{result & 0xffffffff:08X}")


def adopt(stack, obj):
    if not obj:
        raise OSError("COM returned a null object")
    stack.callback(com, obj, 2, UINT, [])  # IUnknown::Release
    return obj


def output(stack, label, obj, slot, types, *args):
    result = PTR()
    check(label, com(obj, slot, HRESULT, [*types, OUT], *args, ct.byref(result)))
    if not result:
        raise OSError(f"{label}: returned a null object")
    return adopt(stack, result)


def query(stack, obj, iid):
    return output(stack, f"QueryInterface({iid})", obj, 0, [PTR], guid(iid))


def device(stack, role, adapter_index, adapter_luid=None, flags=PROBE_DEVICE_FLAGS):
    factory, device_ptr, context = PTR(), PTR(), PTR()
    create_factory = api("dxgi", "CreateDXGIFactory1", HRESULT, PTR, OUT)
    check("CreateDXGIFactory1", create_factory(guid(FACTORY), ct.byref(factory)))
    adopt(stack, factory)
    if adapter_luid is None:
        adapter = output(stack, "EnumAdapters1", factory, 12, [UINT], adapter_index)
        desc = AdapterDesc()
        check("GetDesc1", com(adapter, 10, HRESULT, [PTR], ct.byref(desc)))
    else:
        adapter = None
        for index in range(32):
            candidate = PTR()
            result = com(factory, 12, HRESULT, [UINT, OUT], index, ct.byref(candidate))
            if result & 0xffffffff == 0x887A0002:  # DXGI_ERROR_NOT_FOUND
                break
            check("EnumAdapters1", result)
            adopt(stack, candidate)
            desc = AdapterDesc()
            check("GetDesc1", com(candidate, 10, HRESULT, [PTR], ct.byref(desc)))
            if desc.luid == adapter_luid:
                adapter = candidate
                break
        if adapter is None:
            raise RuntimeError(f"Reader adapter LUID 0x{adapter_luid:X} is unavailable in the writer session")

    session = UINT()
    get_session = api("kernel32", "ProcessIdToSessionId", wt.BOOL, UINT, ct.POINTER(UINT))
    if not get_session(api("kernel32", "GetCurrentProcessId", UINT)(), ct.byref(session)):
        raise ct.WinError(ct.get_last_error())
    if desc.flags & 2 or not desc.luid:
        raise RuntimeError(f"{role}: a nonzero hardware adapter LUID is required")
    print(f"{role}: session={session.value} selected_luid=0x{desc.luid:016X} device_flags=0x{flags:X}", flush=True)
    create_device = api("d3d11", "D3D11CreateDevice", HRESULT, PTR, UINT, PTR, UINT,
                        PTR, UINT, UINT, OUT, PTR, OUT)
    check(f"{role}: D3D11CreateDevice", create_device(adapter, 0, None, flags, None, 0, 7,
                                             ct.byref(device_ptr), None, ct.byref(context)))
    dev, ctx = adopt(stack, device_ptr), adopt(stack, context)
    dxgi = query(stack, dev, DXGI_DEVICE)
    actual_adapter = output(stack, f"{role}: GetAdapter", dxgi, 7, [])
    actual_adapter1 = query(stack, actual_adapter, ADAPTER1)
    actual = AdapterDesc()
    check(f"{role}: device GetDesc1", com(actual_adapter1, 10, HRESULT, [PTR], ct.byref(actual)))
    print(f"{role}: actual_luid=0x{actual.luid:016X}", flush=True)
    if actual.flags & 2 or actual.luid != desc.luid:
        raise RuntimeError(f"{role}: actual hardware adapter does not match selected LUID")
    return dev, ctx, actual.luid


def named_event(stack, name, stage, security=None, create=False, access=0x100002, initial=False):
    if create:
        fn = api("kernel32", "CreateEventW", PTR, PTR, wt.BOOL, wt.BOOL, wt.LPCWSTR)
        ct.set_last_error(0)
        handle = fn(security, False, initial, name)
    else:
        fn = api("kernel32", "OpenEventW", PTR, UINT, wt.BOOL, wt.LPCWSTR)
        handle = fn(access, False, name)
    error = ct.get_last_error()
    if not handle or (create and error == 183):  # ERROR_ALREADY_EXISTS
        if handle:
            api("kernel32", "CloseHandle", wt.BOOL, PTR)(handle)
        raise OSError(f"{stage}: Win32 {error}")
    stack.callback(api("kernel32", "CloseHandle", wt.BOOL, PTR), handle)
    return handle


def signal(event):
    if not api("kernel32", "SetEvent", wt.BOOL, PTR)(event):
        raise ct.WinError(ct.get_last_error())


def write(adapter, name, luid, flags, product):
    wait = api("kernel32", "WaitForSingleObject", UINT, PTR, UINT)
    with ExitStack() as stack:
        dev, ctx, _ = device(stack, "writer", adapter, luid, flags)
        dev1 = query(stack, dev, DEVICE1)
        query_desc = (UINT * 2)(0, 0)  # D3D11_QUERY_EVENT; create before opening slots, as in Yomori.
        completed = output(stack, "writer: CreateQuery", dev, 24, [PTR], ct.byref(query_desc))
        opened = []
        for index in range(2):
            stage = f"writer slot={index}"
            print(f"{stage} OpenSharedResourceByName begin", flush=True)
            texture = output(stack, f"{stage} OpenSharedResourceByName", dev1, 49,
                             [wt.LPCWSTR, UINT, PTR], f"{name}_{index}", ACCESS, guid(TEXTURE2D))
            print(f"{stage} OpenSharedResourceByName OK", flush=True)
            writable = named_event(stack, f"{name}_write{index}", f"{stage} OpenEvent(writable)",
                                   access=0x100000 if product else 0x100002)
            ready = named_event(stack, f"{name}_ready{index}", f"{stage} OpenEvent(ready)",
                                access=0x0002 if product else 0x100002)
            print(f"{stage} OpenEvent(writable,ready) OK", flush=True)
            opened.append((texture, ready, writable))

        buffers, descriptors = [], []
        for index, (texture, ready, writable) in enumerate(opened):
            stage = f"writer slot={index}"
            desc = TextureDesc()
            com(texture, 10, None, [PTR], ct.byref(desc))  # ID3D11Texture2D::GetDesc
            print(f"{stage} GetDesc size={desc.width}x{desc.height} format={desc.format} "
                  f"bind=0x{desc.bind:X} misc=0x{desc.misc:X}", flush=True)
            descriptors.append((desc.width, desc.height, desc.format))
            view = output(stack, f"{stage} CreateRenderTargetView", dev, 9, [PTR, PTR], texture, None)
            buffers.append((view, ready, writable))
        if descriptors[0] != descriptors[1]:
            raise RuntimeError("writer: opening succeeded, but the two slot descriptors do not match")
        for frame, color in enumerate(FRAMES):
            view, ready, writable = buffers[frame % len(buffers)]
            if wait(writable, 8000) != 0:
                raise TimeoutError(f"Writer timed out waiting for buffer for frame {frame}")
            com(ctx, 50, None, [PTR, PTR], view, (ct.c_float * 4)(*color))
            com(ctx, 28, None, [PTR], completed)  # End
            com(ctx, 111, None, [])  # Flush submits but doesn't wait for the write.
            deadline = time.monotonic() + 2
            done = wt.BOOL()
            while True:
                result = com(ctx, 29, HRESULT, [PTR, PTR, UINT, UINT],
                             completed, ct.byref(done), ct.sizeof(done), 1)
                check("GetData", result)
                if result == 0 and done.value:
                    break
                if time.monotonic() >= deadline:
                    raise TimeoutError("GPU write did not complete")
                time.sleep(0.001)
            signal(ready)
            print(f"Writer published frame {frame}", flush=True)


def security_sddl(writer_sid, product):
    if product:
        return f"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;{writer_sid})"
    return f"D:P(A;;GA;;;OW)(A;;GA;;;SY)(A;;GA;;;{writer_sid})"


def stop_child(writer):
    if writer.poll() is None:
        writer.terminate()
        try:
            writer.wait(3)
        except subprocess.TimeoutExpired:
            print("reader: child did not exit after termination", file=sys.stderr, flush=True)


def reader(adapter, luid, writer_sid, same_session, writer_timeout, width, height,
           reader_flags, writer_flags, profile):
    product = profile == "product"
    manual_writer = writer_sid is not None and not same_session
    close = api("kernel32", "CloseHandle", wt.BOOL, PTR)
    wait = api("kernel32", "WaitForSingleObject", UINT, PTR, UINT)
    namespace = "Global" if writer_sid else "Local"
    name = f"{namespace}\\YomoriGpuProbe_{uuid.uuid4().hex}"
    print(f"reader: profile={profile} namespace={namespace} texture={width}x{height} "
          f"texture_flags=0x{SHARED_NT:X} writer={'manual' if manual_writer else 'child'}", flush=True)
    with ExitStack() as stack:
        dev, _, luid = device(stack, "reader", adapter, luid, reader_flags)
        factory = PTR()
        create_factory = api("dcomp", "CreatePresentationFactory", HRESULT, PTR, PTR, OUT)
        check("CreatePresentationFactory", create_factory(dev, guid(PRESENTATION_FACTORY), ct.byref(factory)))
        adopt(stack, factory)
        if not com(factory, 3, ct.c_ubyte, []):
            raise RuntimeError("Composition Swapchain presentation unsupported")
        manager = output(stack, "CreatePresentationManager", factory, 5, [])
        create_handle = api("dcomp", "DCompositionCreateSurfaceHandle", HRESULT, UINT, PTR, OUT)
        surface_handle = PTR()
        check("DCompositionCreateSurfaceHandle", create_handle(3, None, ct.byref(surface_handle)))
        stack.callback(close, surface_handle)
        surface = output(stack, "CreatePresentationSurface", manager, 4, [PTR], surface_handle)
        check("SetAlphaMode", com(surface, 6, HRESULT, [UINT], 3))  # DXGI_ALPHA_MODE_IGNORE
        check("SetSourceRect", com(surface, 7, HRESULT, [PTR], ct.byref(wt.RECT(0, 0, width, height))))

        create_window = api("user32", "CreateWindowExW", PTR, UINT, wt.LPCWSTR, wt.LPCWSTR,
                            UINT, ct.c_int, ct.c_int, ct.c_int, ct.c_int, PTR, PTR, PTR, PTR)
        window_width, window_height = min(width, 320), min(height, 240)
        hwnd = create_window(0x00200008, "Static", "Yomori composition probe", 0x90000000,
                             80, 80, window_width, window_height, None, None, None, None)
        if not hwnd:
            raise ct.WinError(ct.get_last_error())
        stack.callback(api("user32", "DestroyWindow", wt.BOOL, PTR), hwnd)
        peek = api("user32", "PeekMessageW", wt.BOOL, PTR, PTR, UINT, UINT, UINT)
        translate = api("user32", "TranslateMessage", wt.BOOL, PTR)
        dispatch = api("user32", "DispatchMessageW", ct.c_ssize_t, PTR)

        def pump_messages():
            message = wt.MSG()
            while peek(ct.byref(message), None, 0, 0, 1):
                translate(ct.byref(message))
                dispatch(ct.byref(message))

        dxgi_device = query(stack, dev, DXGI_DEVICE)
        comp = PTR()
        create_comp = api("dcomp", "DCompositionCreateDevice", HRESULT, PTR, PTR, OUT)
        check("DCompositionCreateDevice", create_comp(dxgi_device, guid(COMPOSITION_DEVICE), ct.byref(comp)))
        adopt(stack, comp)
        target = output(stack, "CreateTargetForHwnd", comp, 6, [PTR, wt.BOOL], hwnd, True)
        visual = output(stack, "CreateVisual", comp, 7, [])
        content = output(stack, "CreateSurfaceFromHandle", comp, 10, [PTR], surface_handle)
        check("SetContent", com(visual, 15, HRESULT, [PTR], content))
        check("SetRoot", com(target, 3, HRESULT, [PTR], visual))
        check("Commit", com(comp, 3, HRESULT, []))
        check("WaitForCommitCompletion", com(comp, 4, HRESULT, []))

        security = None
        if writer_sid:
            descriptor = PTR()
            sddl = security_sddl(writer_sid, product)
            convert = api("advapi32", "ConvertStringSecurityDescriptorToSecurityDescriptorW",
                          wt.BOOL, wt.LPCWSTR, UINT, OUT, PTR)
            if not convert(sddl, 1, ct.byref(descriptor), None):
                raise ct.WinError(ct.get_last_error())
            stack.callback(api("kernel32", "LocalFree", PTR, PTR), descriptor)
            attrs = SecurityAttributes(ct.sizeof(SecurityAttributes), descriptor, False)
            security = ct.byref(attrs)

        buffers = []
        for index in range(2):
            stage = f"reader slot={index}"
            desc = TextureDesc(width, height, 1, 1, BGRA8, 1, 0, 0, RTV, 0, SHARED_NT)
            texture = output(stack, f"{stage} CreateTexture2D", dev, 5, [PTR, PTR], ct.byref(desc), None)
            if product:
                com(texture, 8, None, [UINT], MAX_EVICTION_PRIORITY)  # ID3D11Resource::SetEvictionPriority
            resource = query(stack, texture, RESOURCE1)
            handle = PTR()
            check(f"{stage} CreateSharedHandle", com(resource, 13, HRESULT, [PTR, UINT, wt.LPCWSTR, OUT],
                                                      security, ACCESS, f"{name}_{index}", ct.byref(handle)))
            if not handle:
                raise RuntimeError(f"{stage} CreateSharedHandle returned a null handle")
            stack.callback(close, handle)
            print(f"{stage} CreateSharedHandle OK", flush=True)
            buffer = output(stack, f"{stage} AddBufferFromResource", manager, 3, [PTR], texture)
            event = PTR()
            check(f"{stage} GetAvailableEvent", com(buffer, 3, HRESULT, [OUT], ct.byref(event)))
            stack.callback(close, event)
            ready = named_event(stack, f"{name}_ready{index}", f"{stage} CreateEvent(ready)", security, create=True)
            writable = named_event(stack, f"{name}_write{index}", f"{stage} CreateEvent(writable)",
                                   security, create=True, initial=True)
            print(f"{stage} AddBufferFromResource and events OK; texture handle retained", flush=True)
            buffers.append((buffer, event, ready, writable))

        args = ["--profile", profile, "--writer-device-flags", hex(writer_flags), "--luid", hex(luid), "--write", name]
        writer = None
        if manual_writer:
            print("Target session, from the directory containing the probe:", flush=True)
            print(subprocess.list2cmdline(["python", "direct_gpu_presentation_probe.py", *args]), flush=True)
        else:
            writer = subprocess.Popen([sys.executable, str(Path(__file__).resolve()), *args])
            stack.callback(stop_child, writer)

        get_dc = api("user32", "GetDC", PTR, PTR)
        release_dc = api("user32", "ReleaseDC", ct.c_int, PTR, PTR)
        get_pixel = api("gdi32", "GetPixel", UINT, PTR, ct.c_int, ct.c_int)
        for frame, expected in enumerate((0x0000FF, 0x00FF00, 0xFF0000)):
            buffer, available, ready, _ = buffers[frame % len(buffers)]
            deadline = time.monotonic() + (writer_timeout if manual_writer and not frame else 5)
            while (result := wait(ready, 10)) == WAIT_TIMEOUT:
                pump_messages()
                if writer is not None and writer.poll() not in (None, 0):
                    raise RuntimeError(f"Writer exited with code {writer.returncode}")
                if time.monotonic() >= deadline:
                    raise TimeoutError(f"Writer did not publish frame {frame}")
            if result != 0:
                raise OSError(f"Waiting for frame failed: {result}")
            check("SetBuffer", com(surface, 4, HRESULT, [PTR], buffer))
            check("Present", com(manager, 9, HRESULT, []))
            deadline = time.monotonic() + 5
            while True:
                pump_messages()
                dc = get_dc(None)
                try:
                    pixel = get_pixel(dc, 80 + window_width // 2, 80 + window_height // 2)
                finally:
                    release_dc(None, dc)
                if pixel == expected:
                    break
                if time.monotonic() >= deadline:
                    raise RuntimeError(f"Frame {frame}: screen pixel 0x{pixel:08X}, expected 0x{expected:08X}")
                time.sleep(0.02)
            if wait(available, 0) != WAIT_TIMEOUT:
                raise RuntimeError(f"Frame {frame} still visible but buffer marked reusable")
            print(f"Frame {frame} displayed (0x{pixel:06X}); its buffer is busy", flush=True)
            if frame:
                _, old_available, _, old_writable = buffers[(frame - 1) % len(buffers)]
                if wait(old_available, 2000) != 0:
                    raise TimeoutError("Previous buffer did not become available")
                signal(old_writable)
                print("Previous buffer retired and returned to writer", flush=True)
        if writer is not None:
            try:
                status = writer.wait(5)
            except subprocess.TimeoutExpired:
                raise TimeoutError("Writer did not exit after publishing frames") from None
            if status:
                raise RuntimeError(f"Writer exited with code {status}")


def bounded_int(low, high):
    def parse(value):
        try:
            number = int(value, 0)
        except ValueError:
            raise argparse.ArgumentTypeError("expected a decimal or 0x-prefixed integer") from None
        if not low <= number <= high:
            raise argparse.ArgumentTypeError(f"expected a value between {low} and {high}")
        return number
    return parse


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adapter", type=bounded_int(0, 31), default=0, help="DXGI adapter index in this session")
    parser.add_argument("--profile", choices=("legacy", "product"), default="legacy",
                        help="product uses production texture size, device flags, priority and ACL")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--write", metavar="NAME")
    mode.add_argument("--writer-sid", metavar="SID", help="target Windows SID; prefer the private prompt")
    mode.add_argument("--prompt-writer-sid", action="store_true", help="enter the target SID without echo")
    parser.add_argument("--same-session", action="store_true", help="run the writer as a child with the same Global ACL")
    parser.add_argument("--luid", type=bounded_int(1, (1 << 64) - 1), help="explicit hardware adapter LUID")
    parser.add_argument("--width", type=bounded_int(1, 16384), help="texture width (legacy 128, product 1920)")
    parser.add_argument("--height", type=bounded_int(1, 16384), help="texture height (legacy 128, product 1080)")
    parser.add_argument("--reader-device-flags", type=bounded_int(0, 0xFFFFFFFF), metavar="FLAGS",
                        help="override reader D3D11CreateDevice flags (legacy 0x29, product 0x20)")
    parser.add_argument("--writer-device-flags", type=bounded_int(0, 0xFFFFFFFF), metavar="FLAGS",
                        help="override writer D3D11CreateDevice flags (legacy 0x29, product 0x20)")
    parser.add_argument("--writer-timeout", type=bounded_int(1, 3600), default=90,
                        help="seconds to start the manual writer")
    args = parser.parse_args(argv)
    if args.same_session and not (args.writer_sid or args.prompt_writer_sid):
        parser.error("--same-session requires --writer-sid or --prompt-writer-sid to retain the Global ACL")
    if not args.write and args.profile == "product" and not (args.writer_sid or args.prompt_writer_sid):
        parser.error("the product reader requires --writer-sid or --prompt-writer-sid")
    if args.prompt_writer_sid:
        if not sys.stdin.isatty():
            parser.error("the private SID prompt requires a terminal")
        args.writer_sid = getpass("Target Windows SID: ").strip()
    if args.writer_sid is not None and not re.fullmatch(r"S-1-[0-9]+(?:-[0-9]+)+", args.writer_sid):
        parser.error("invalid Windows SID format")
    flags = PRODUCT_DEVICE_FLAGS if args.profile == "product" else PROBE_DEVICE_FLAGS
    if args.reader_device_flags is None:
        args.reader_device_flags = flags
    if args.writer_device_flags is None:
        args.writer_device_flags = flags
    args.width = args.width or (1920 if args.profile == "product" else SIZE)
    args.height = args.height or (1080 if args.profile == "product" else SIZE)
    return args


def main(argv=None):
    args = parse_args(argv)
    if sys.platform != "win32":
        raise RuntimeError("This probe requires Windows")
    if args.write:
        write(args.adapter, args.write, args.luid, args.writer_device_flags, args.profile == "product")
    else:
        reader(args.adapter, args.luid, args.writer_sid, args.same_session, args.writer_timeout,
               args.width, args.height, args.reader_device_flags, args.writer_device_flags, args.profile)


if __name__ == "__main__":
    try:
        main()
    except (OSError, RuntimeError) as exc:
        # Unhandled Win32 exceptions may contain local file paths. Our stage
        # errors carry no SID, account name, script path or numeric handle.
        message = f"Win32 {exc.winerror}" if getattr(exc, "winerror", None) is not None else str(exc)
        print(f"probe failed: {message}", file=sys.stderr, flush=True)
        sys.exit(1)
