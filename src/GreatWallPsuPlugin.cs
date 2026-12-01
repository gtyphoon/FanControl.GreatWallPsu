using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using FanControl.Plugins;

namespace GreatWallPsu
{
    /// <summary>
    /// 长城 GW-EPS750SC 电源 FanControl 插件。
    /// 通过厂商自定义 HID 接口 (VID_04D8&PID_003F, 65 字节报文) 读取风扇转速/温度，
    /// 并下发目标转速控制电源风扇。
    /// </summary>
    public class GreatWallPsuPlugin : IPlugin2
    {
        private const ushort Vid = 0x04D8;
        private const ushort Pid = 0x003F;

        // 实测区间：设 500 会被设备夹到 ~544，2200 是官方软件允许的上限（2250 会被夹回 2200）
        private const int MinRpm = 550;
        private const int MaxRpm = 2200;
        // 设备对"一次跨太大"的设定会整条忽略并掉回自动曲线，因此必须小步下发；实测 +200 稳定生效
        private const int StepRpm = 200;
        private const int StepMs = 300;

        private readonly IPluginLogger _logger;
        private readonly object _lock = new object();

        private HidDevice _dev;
        private DateTime _lastPoll = DateTime.MinValue;
        private DateTime _lastStep = DateTime.MinValue;
        private int? _targetRpm;   // 最终目标转速
        private int _cmdRpm;       // 已经下发到的中间值
        private float? _percent;
        private int _driftCount;
        private Thread _worker;
        private volatile bool _stop;

        private int? _rpm;
        private int? _temp;
        private float? _pin;

        public GreatWallPsuPlugin()
        {
        }

        public GreatWallPsuPlugin(IPluginLogger logger)
        {
            _logger = logger;
        }

        public string Name
        {
            get { return "长城电源 GW-EPS750SC"; }
        }

        private void Log(string msg)
        {
            if (_logger != null)
                _logger.Log("[GreatWallPsu] " + msg);
        }

        public void Initialize()
        {
            lock (_lock)
            {
                CloseDevice();
                try
                {
                    _dev = HidDevice.Open(Vid, Pid);
                    Log("已连接电源 HID 设备");
                }
                catch (Exception ex)
                {
                    _dev = null;
                    Log("连接电源失败: " + ex.Message);
                }
                StartWorker();
            }
        }

        public void Load(IPluginSensorsContainer container)
        {
            container.ControlSensors.Add(new PsuFanControl(this));
            container.FanSensors.Add(new PsuFanSensor(this));
            container.TempSensors.Add(new PsuTempSensor(this));
        }

        public void Update()
        {
            lock (_lock)
            {
                if (_dev == null)
                {
                    // 设备掉线后尝试重连
                    if ((DateTime.Now - _lastPoll).TotalSeconds < 5)
                        return;
                    _lastPoll = DateTime.Now;
                    try
                    {
                        _dev = HidDevice.Open(Vid, Pid);
                        Log("重新连接电源成功");
                    }
                    catch
                    {
                        return;
                    }
                }

                if ((DateTime.Now - _lastPoll).TotalMilliseconds < 400)
                    return;
                _lastPoll = DateTime.Now;

                var st = Poll();
                if (st == null)
                    return;

                _rpm = st.Rpm;
                _temp = st.Temp;
                _pin = st.Power;

                // 设备收到超范围/跨度过大的命令时会整条忽略并掉回自动曲线，这里做偏离检测与恢复
                if (_targetRpm.HasValue && _rpm.HasValue && _cmdRpm == _targetRpm.Value)
                {
                    if (Math.Abs(_rpm.Value - _cmdRpm) > 150)
                    {
                        if (++_driftCount >= 3)
                        {
                            Log("设备回报 " + _rpm.Value + " 偏离设定 " + _cmdRpm + "，从当前值重新爬升");
                            _cmdRpm = Math.Max(MinRpm, Math.Min(MaxRpm, _rpm.Value));
                            _lastStep = DateTime.MinValue;
                            _driftCount = 0;
                        }
                    }
                    else
                    {
                        _driftCount = 0;
                    }
                }
            }
        }

        public void Close()
        {
            _stop = true;
            lock (_lock)
            {
                CloseDevice();
            }
        }

        // ---------------------------------------------------------------- 内部

        private void CloseDevice()
        {
            if (_dev != null)
            {
                try { _dev.Dispose(); } catch { }
                _dev = null;
            }
            _targetRpm = null;
            _percent = null;
            _driftCount = 0;
            _cmdRpm = 0;
            _rpm = null;
            _temp = null;
            _pin = null;
        }

        private PsuStatus Poll()
        {
            try
            {
                var frame = _dev.ReadStatus();
                if (frame == null)
                    return null;
                var st = PsuStatus.Parse(frame);
                if (st.Rpm == 0 && _rpm.HasValue && _rpm.Value > 0)
                {
                    // 命令后设备偶尔回一帧转速为 0 的过渡帧，忽略
                    return null;
                }
                return st;
            }
            catch (Exception ex)
            {
                Log("读取失败: " + ex.Message);
                CloseDevice();
                return null;
            }
        }

        /// <summary>下发一个中间转速值（不含目标管理）。调用方需持有 _lock。</summary>
        private void SendRpm(int rpm)
        {
            if (rpm < MinRpm) rpm = MinRpm;
            if (rpm > MaxRpm) rpm = MaxRpm;
            if (_dev == null) return;
            try
            {
                _dev.WriteCommand(PsuStatus.BuildSetRpm(rpm));
                _cmdRpm = rpm;
                _lastStep = DateTime.Now;
            }
            catch (Exception ex)
            {
                Log("设置转速失败: " + ex.Message);
            }
        }

        private void StartWorker()
        {
            if (_worker != null) return;
            _stop = false;
            _worker = new Thread(WorkerLoop);
            _worker.IsBackground = true;
            _worker.Name = "GreatWallPsuRamp";
            _worker.Start();
        }

        /// <summary>
        /// 爬升线程：把 _cmdRpm 每 300ms 向 _targetRpm 推进最多 200 rpm。
        /// 独立线程是必要的——宿主对插件 Update 的调用频率不可控，靠它下发会一顿一顿。
        /// </summary>
        private void WorkerLoop()
        {
            while (!_stop)
            {
                try
                {
                    lock (_lock)
                    {
                        if (_dev != null && _targetRpm.HasValue &&
                            (DateTime.Now - _lastStep).TotalMilliseconds >= StepMs)
                        {
                            int diff = _targetRpm.Value - _cmdRpm;
                            if (diff != 0)
                                SendRpm(_cmdRpm + Math.Sign(diff) * Math.Min(StepRpm, Math.Abs(diff)));
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log("转速下发异常: " + ex.Message);
                }
                Thread.Sleep(60);
            }
        }

        internal float? FanRpm
        {
            get { return _rpm.HasValue ? (float?)_rpm.Value : null; }
        }

        internal float? Temperature
        {
            get { return _temp.HasValue ? (float?)_temp.Value : null; }
        }

        /// <summary>控制器的当前输出（0-100%），FanControl 用它在卡片上显示百分比。</summary>
        internal float? Percent
        {
            get { return _percent; }
        }

        // ---------------------------------------------------------------- 传感器

        private class PsuFanSensor : IPluginSensor
        {
            private readonly GreatWallPsuPlugin _p;
            public PsuFanSensor(GreatWallPsuPlugin p) { _p = p; }
            public string Id { get { return "GreatWallPsu/Fan"; } }
            public string Name { get { return "电源风扇"; } }
            public float? Value { get { return _p.FanRpm; } }
            public void Update() { }
        }

        private class PsuTempSensor : IPluginSensor
        {
            private readonly GreatWallPsuPlugin _p;
            public PsuTempSensor(GreatWallPsuPlugin p) { _p = p; }
            public string Id { get { return "GreatWallPsu/Temp"; } }
            public string Name { get { return "电源温度"; } }
            public float? Value { get { return _p.Temperature; } }
            public void Update() { }
        }

        private class PsuFanControl : IPluginControlSensor2
        {
            private readonly GreatWallPsuPlugin _p;
            public PsuFanControl(GreatWallPsuPlugin p) { _p = p; }

            public string Id { get { return "GreatWallPsu/FanControl"; } }
            public string Name { get { return "电源风扇控制"; } }
            public float? Value { get { return _p.Percent; } }
            public string PairedFanSensorId { get { return "GreatWallPsu/Fan"; } }

            public void Update() { }

            public void Set(float val)
            {
                if (val < 0) val = 0;
                if (val > 100) val = 100;
                int rpm = MinRpm + (int)Math.Round((MaxRpm - MinRpm) * (val / 100.0));
                lock (_p._lock)
                {
                    if (_p._dev == null) return;
                    // 值没变就不重复下发
                    if (_p._percent.HasValue && Math.Abs(_p._percent.Value - val) < 0.5f &&
                        _p._targetRpm == rpm)
                        return;
                    _p._percent = val;
                    if (!_p._targetRpm.HasValue || _p._cmdRpm == 0)
                    {
                        // 首次进入手动：从设备当前回报值起爬，避免一次跨度太大被设备整条丢弃
                        int start = _p._rpm ?? MinRpm;
                        _p._cmdRpm = Math.Max(MinRpm, Math.Min(MaxRpm, start));
                        _p._lastStep = DateTime.MinValue;
                    }
                    _p._targetRpm = rpm;   // 实际下发由爬升线程按 200rpm/300ms 推进
                }
            }

            public void Reset()
            {
                lock (_p._lock)
                {
                    _p._targetRpm = null;
                    _p._percent = null;
                    _p._driftCount = 0;
                    _p._cmdRpm = 0;
                    if (_p._dev == null) return;
                    try
                    {
                        // 回到电源自身的智控(ECO)曲线
                        _p._dev.WriteCommand(PsuStatus.BuildMode(0));
                    }
                    catch (Exception ex)
                    {
                        _p.Log("恢复自动模式失败: " + ex.Message);
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------- 协议

    /// <summary>一帧电源状态。</summary>
    public class PsuStatus
    {
        public int VoltageIn;
        public float CurrentIn;
        public int Power;
        public int Rpm;
        public float V5;
        public float V12;
        public float V5Sb;
        public float V33;
        public float Vm12;
        public int Temp;
        public float Kwh;

        private const float IinDiv = 1024f;
        private const float V5Div = 102.79f;
        private const float V12Div = 80.46f;
        private const float V5SbDiv = 102.85f;
        private const float V33Div = 102.99f;
        private const float Vm12Div = 43.26f;
        private const float KwhDiv = 6000f;

        public static uint U32(byte[] b, int o)
        {
            return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        }

        public static PsuStatus Parse(byte[] b)
        {
            if (b == null || b.Length < 49 || b[1] != 0xAA || b[2] != 0x7E || b[3] != 0x81)
                return null;
            var s = new PsuStatus();
            s.VoltageIn = (int)U32(b, 4);
            s.CurrentIn = U32(b, 8) / IinDiv;
            s.Power = (int)U32(b, 12);
            s.Rpm = (int)U32(b, 16);
            s.V5 = U32(b, 21) / V5Div;
            s.V12 = U32(b, 25) / V12Div;
            s.V5Sb = U32(b, 29) / V5SbDiv;
            s.V33 = U32(b, 33) / V33Div;
            s.Vm12 = U32(b, 37) / Vm12Div;
            s.Temp = (int)U32(b, 41);
            s.Kwh = U32(b, 45) / KwhDiv;
            return s;
        }

        public static byte[] BuildRead()
        {
            var f = new byte[65];
            f[0] = 0x00; f[1] = 0xAA; f[2] = 0x7E; f[3] = 0x82;
            return f;
        }

        public static byte[] BuildSetRpm(int rpm)
        {
            var f = new byte[65];
            f[0] = 0x00; f[1] = 0xAA; f[2] = 0x7E; f[3] = 0x82;
            f[4] = (byte)(rpm & 0xFF);
            f[5] = (byte)((rpm >> 8) & 0xFF);
            f[6] = 0x00;
            return f;
        }

        /// <summary>模式：0=智控(ECO) 1=温控 2=清空电量计数</summary>
        public static byte[] BuildMode(byte sub)
        {
            var f = new byte[65];
            f[0] = 0x00; f[1] = 0xAA; f[2] = 0x7E; f[3] = 0x80;
            f[6] = sub;
            return f;
        }
    }

    // -------------------------------------------------------------------- HID

    /// <summary>最小化的 HID 通道（overlapped IO + 超时）。</summary>
    internal class HidDevice : IDisposable
    {
        private const int ReportLen = 65;
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareReadWrite = 0x00000003;
        private const uint OpenExisting = 3;
        private const uint FileFlagOverlapped = 0x40000000;
        private const int ErrorIoPending = 997;
        private const int ErrorNoMoreItems = 259;

        private IntPtr _handle;
        private IntPtr _event;
        private readonly object _sync = new object();

        public static HidDevice Open(ushort vid, ushort pid)
        {
            foreach (var path in EnumerateHidPaths())
            {
                ushort v, p;
                if (!TryGetVidPid(path, out v, out p) || v != vid || p != pid)
                    continue;
                var dev = new HidDevice();
                dev._handle = CreateFileW(path, GenericRead | GenericWrite, FileShareReadWrite,
                                          IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
                if (dev._handle == new IntPtr(-1) || dev._handle == IntPtr.Zero)
                {
                    dev.Dispose();
                    continue;
                }
                dev._event = CreateEventW(IntPtr.Zero, true, false, null);
                if (dev._event == IntPtr.Zero)
                {
                    dev.Dispose();
                    continue;
                }
                return dev;
            }
            throw new InvalidOperationException("未找到长城电源 HID 设备 (04D8:003F)");
        }

        public byte[] ReadStatus()
        {
            lock (_sync)
            {
                if (_handle == IntPtr.Zero)
                    return null;
                Write(PsuStatus.BuildRead());
                return Read();
            }
        }

        public void WriteCommand(byte[] frame)
        {
            lock (_sync)
            {
                if (_handle == IntPtr.Zero)
                    throw new ObjectDisposedException("HidDevice");
                Write(frame);
                Read();   // 吃掉应答，保持请求/应答配对
            }
        }

        private void Write(byte[] frame)
        {
            var buf = new byte[ReportLen];
            Array.Copy(frame, buf, Math.Min(frame.Length, ReportLen));
            int written;
            var ov = new Overlapped();
            ov.hEvent = _event;
            ResetEvent(_event);
            bool ok = WriteFile(_handle, buf, ReportLen, out written, ref ov);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ErrorIoPending)
                    throw new Win32Exception(err);
                if (WaitForSingleObject(_event, 1000) != 0)
                {
                    CancelIoEx(_handle, ref ov);
                    throw new TimeoutException("写入超时");
                }
                GetOverlappedResult(_handle, ref ov, out written, false);
            }
        }

        private byte[] Read()
        {
            var buf = new byte[ReportLen];
            int read;
            var ov = new Overlapped();
            ov.hEvent = _event;
            ResetEvent(_event);
            bool ok = ReadFile(_handle, buf, ReportLen, out read, ref ov);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ErrorIoPending)
                    throw new Win32Exception(err);
                if (WaitForSingleObject(_event, 1000) != 0)
                {
                    CancelIoEx(_handle, ref ov);
                    return null;
                }
                if (!GetOverlappedResult(_handle, ref ov, out read, false))
                    return null;
            }
            if (read < 65)
                return null;
            return buf;
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero)
            {
                CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
            if (_event != IntPtr.Zero)
            {
                CloseHandle(_event);
                _event = IntPtr.Zero;
            }
        }

        // ---------------- 枚举

        private static IEnumerable<string> EnumerateHidPaths()
        {
            var list = new List<string>();
            var guid = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030");
            IntPtr set = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, 0x12);
            if (set == new IntPtr(-1))
                return list;
            try
            {
                uint index = 0;
                var did = new SP_DEVICE_INTERFACE_DATA();
                did.cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                while (SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref did))
                {
                    index++;
                    uint need;
                    SetupDiGetDeviceInterfaceDetailW(set, ref did, IntPtr.Zero, 0, out need, IntPtr.Zero);
                    if (need == 0)
                        continue;
                    IntPtr buffer = Marshal.AllocHGlobal((int)need);
                    try
                    {
                        Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                        if (SetupDiGetDeviceInterfaceDetailW(set, ref did, buffer, need, out need, IntPtr.Zero))
                            list.Add(Marshal.PtrToStringUni(new IntPtr(buffer.ToInt64() + 4)));
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
            return list;
        }

        private static bool TryGetVidPid(string path, out ushort vid, out ushort pid)
        {
            vid = 0; pid = 0;
            IntPtr h = CreateFileW(path, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (h == new IntPtr(-1))
                return false;
            try
            {
                var attr = new HIDD_ATTRIBUTES();
                attr.Size = Marshal.SizeOf(typeof(HIDD_ATTRIBUTES));
                if (!HidD_GetAttributes(h, ref attr))
                    return false;
                vid = attr.VendorID;
                pid = attr.ProductID;
                return true;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Overlapped
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public int Offset;
            public int OffsetHigh;
            public IntPtr hEvent;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDD_ATTRIBUTES
        {
            public int Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string enumerator,
            IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid guid,
            uint index, ref SP_DEVICE_INTERFACE_DATA data);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data,
            IntPtr detail, uint size, out uint needed, IntPtr devInfo);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetAttributes(IntPtr h, ref HIDD_ATTRIBUTES attr);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(IntPtr h, byte[] buffer, int bytes, out int read,
            ref Overlapped ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(IntPtr h, byte[] buffer, int bytes, out int written,
            ref Overlapped ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(IntPtr h, ref Overlapped ov, out int transferred,
            bool wait);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(IntPtr h, ref Overlapped ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateEventW(IntPtr security, bool manualReset, bool initialState,
            string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ResetEvent(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr h, uint ms);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);
    }
}
