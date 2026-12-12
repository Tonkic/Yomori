using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace Yomori.Services;

// One producer/consumer pair per stream. A slow reader can only stall its own
// slot. No reference to a view, its immediate context or its presentation events.
internal sealed class DirectFrameSlot : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11Texture2D _input, _output;
    private readonly IDXGIKeyedMutex _writer;
    private readonly IDXGIKeyedMutex? _reader;
    private readonly SafeFileHandle _inputHandle;
    private readonly SafeFileHandle? _outputHandle;
    private readonly IntPtr _pixels;
    private readonly int _width, _height;
    private readonly long _budget;
    private static long _reserved;
    private int _disposed;
    internal string Target { get; } = @"Global\YomoriFrame_" + Guid.NewGuid().ToString("N");
    internal string Resource { get; } = @"Local\YomoriRead_" + Guid.NewGuid().ToString("N");

    internal DirectFrameSlot(long luid, int width, int height, string user, string format)
    {
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 16777216)
            throw new InvalidOperationException("显存帧尺寸超限");
        (_width, _height) = (width, height);
        var bytes = checked(width * height * 4);
        _budget = format == "bgra8" ? bytes * 3L + 16 : bytes * 2L;
        var total = Interlocked.Add(ref _reserved, _budget);
        try
        {
            if (total > 256L * 1024 * 1024) throw new InvalidOperationException("显存取帧缓冲区预算已满");
            _device = CreateDevice(luid);
            _context = _device.ImmediateContext;
            var desc = new Texture2DDescription
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.SharedNTHandle | ResourceOptionFlags.SharedKeyedMutex,
            };
            _input = _device.CreateTexture2D(desc);
            _writer = _input.QueryInterface<IDXGIKeyedMutex>();
            _inputHandle = Share(_input, Target, DirectGpuControlBlock.TryResolveUserSid(user), false);
            using var me = WindowsIdentity.GetCurrent();
            if (format == "d3d11")
            {
                // Expose only the validated copy, never the producer's writable handle.
                _output = _device.CreateTexture2D(desc);
                _reader = _output.QueryInterface<IDXGIKeyedMutex>();
                _outputHandle = Share(_output, Resource, me.User?.Value, true);
            }
            else
            {
                desc.MiscFlags = 0;
                desc.BindFlags = 0;
                desc.Usage = ResourceUsage.Staging;
                desc.CPUAccessFlags = CpuAccessFlags.Read;
                _output = _device.CreateTexture2D(desc);
                if (format == "bgra8")
                {
                    if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(me.User?.Value, out var sd, out _, true))
                        throw new InvalidOperationException("无法建立只读帧 ACL");
                    try
                    {
                        var sa = new RdpD3DRenderer.Win32SecurityAttributes {
                            nLength = (uint)Marshal.SizeOf<RdpD3DRenderer.Win32SecurityAttributes>(), lpSecurityDescriptor = sd };
                        _outputHandle = CreateFileMappingW(new IntPtr(-1), ref sa, 4, 0, (uint)bytes + 16, Resource);
                        if (_outputHandle.IsInvalid || Marshal.GetLastWin32Error() == 183)
                            throw new InvalidOperationException("无法独占创建只读帧映射");
                        _pixels = MapViewOfFile(_outputHandle, 2, 0, 0, (nuint)(bytes + 16));
                        if (_pixels == IntPtr.Zero) throw new InvalidOperationException("帧映射失败");
                    }
                    finally { DirectGpuControlBlock.FreeSecurityDescriptor(sd); }
                }
            }
        }
        catch { Dispose(); throw; }
    }

    private static ID3D11Device CreateDevice(long luid)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out var candidate).Success; i++)
        using (candidate)
        {
            var adapter = candidate.Description1;
            if ((((long)adapter.Luid.HighPart << 32) | (uint)adapter.Luid.LowPart) != luid ||
                ((uint)adapter.Flags & 2) != 0) continue;
            var hr = D3D11.D3D11CreateDevice(candidate, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 }, out ID3D11Device? device);
            if (hr.Success && device != null) return device;
            device?.Dispose();
            break;
        }
        throw new InvalidOperationException("找不到与代理匹配的硬件显卡");
    }

    private static SafeFileHandle Share(ID3D11Texture2D texture, string name, string? sid, bool readOnly)
    {
        if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(sid, out var sd, out _, readOnly))
            throw new InvalidOperationException("无法建立共享纹理 ACL");
        try { return new SafeFileHandle(RdpD3DRenderer.CreateNamedTextureHandle(texture, name, sd, readOnly), true); }
        finally { DirectGpuControlBlock.FreeSecurityDescriptor(sd); }
    }

    private static unsafe void Transfer(IDXGIKeyedMutex mutex, ulong from, ulong to, Action action)
    {
        var obj = mutex.NativePointer;
        var table = *(IntPtr**)obj;
        var acquire = (delegate* unmanaged[Stdcall]<IntPtr, ulong, uint, int>)table[8];
        var release = (delegate* unmanaged[Stdcall]<IntPtr, ulong, int>)table[9];
        if (acquire(obj, from, 250) != 0) throw new InvalidOperationException("显存槽超时或所有者异常退出");
        try { action(); }
        finally
        {
            if (release(obj, to) != 0) throw new InvalidOperationException("无法归还显存槽");
            GC.KeepAlive(mutex);
        }
    }

    internal void CheckReturned()
    {
        // A control-plane acknowledgement alone cannot prove GPU work finished.
        if (_reader != null) Transfer(_reader, 0, 0, static () => { });
    }

    internal unsafe string Deliver(long sourceSeq, int[]? crop = null, int? maxWidth = null)
    {
        void Copy() { _context.CopyResource(_output, _input); _context.Flush(); }
        if (_reader != null)
        {
            Transfer(_reader, 0, 1, () => Transfer(_writer, 1, 0, Copy));
            return string.Empty;
        }
        Transfer(_writer, 1, 0, Copy);
        var mapped = _context.Map(_output, 0, MapMode.Read, MapFlags.None);
        try
        {
            int stride = checked((int)mapped.RowPitch), rowBytes = _width * 4;
            if (mapped.DataPointer == IntPtr.Zero || stride < rowBytes) throw new InvalidOperationException("无效的显存行距");
            if (_pixels != IntPtr.Zero)
            {
                var start = (byte*)_pixels;
                var end = start + 8 + checked(rowBytes * _height);
                Volatile.Write(ref *(long*)start, 0L);
                Thread.MemoryBarrier();
                for (int row = 0; row < _height; row++)
                    Buffer.MemoryCopy((byte*)mapped.DataPointer + checked(row * stride), start + 8 + row * rowBytes, rowBytes, rowBytes);
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(new Span<byte>(end, 8), sourceSeq);
                Volatile.Write(ref *(long*)start, sourceSeq);
                return string.Empty;
            }
            using var image = new Bitmap(_width, _height, stride, PixelFormat.Format32bppRgb, mapped.DataPointer);
            var rect = crop is null ? new Rectangle(0, 0, _width, _height) : new Rectangle(crop[0], crop[1], crop[2], crop[3]);
            using var region = crop is null ? null : image.Clone(rect, PixelFormat.Format32bppRgb);
            var width = maxWidth is > 0 ? Math.Min(maxWidth.Value, rect.Width) : rect.Width;
            var height = ScaledHeight(rect.Width, rect.Height, width);
            using var scaled = width == rect.Width ? null : new Bitmap(region ?? image, width, height);
            using var png = new MemoryStream();
            (scaled ?? region ?? image).Save(png, ImageFormat.Png);
            if (png.Length > (AgentProtocol.MaxShotLineBytes - 1024) / 4 * 3)
                throw new InvalidOperationException("PNG 超过协议上限，请缩小截取区域");
            return Convert.ToBase64String(png.GetBuffer(), 0, checked((int)png.Length));
        }
        finally { _context.Unmap(_output, 0); }
    }

    internal static int ScaledHeight(int w, int h, int width) => Math.Max(1, (int)(((long)h * width + w / 2) / w));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_pixels != IntPtr.Zero) UnmapViewOfFile(_pixels);
        _outputHandle?.Dispose(); _inputHandle?.Dispose();
        _reader?.Dispose(); _writer?.Dispose();
        _output?.Dispose(); _input?.Dispose(); _context?.Dispose(); _device?.Dispose();
        Interlocked.Add(ref _reserved, -_budget);
    }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileMappingW(IntPtr file, ref RdpD3DRenderer.Win32SecurityAttributes security,
        uint protect, uint high, uint low, string name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(SafeFileHandle handle, uint access, uint high, uint low, nuint bytes);
    [DllImport("kernel32")]
    private static extern bool UnmapViewOfFile(IntPtr address);
}
