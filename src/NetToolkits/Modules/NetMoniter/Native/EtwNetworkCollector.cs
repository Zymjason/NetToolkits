using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>
/// Kernel-Network ETW collector (enhanced mode, requires administrator).
/// Consumes EVENT_TRACE_TYPE_SEND / RECEIVE MOF events which carry { PID, size, daddr, saddr, dport, sport }.
/// </summary>
internal sealed unsafe class EtwNetworkCollector : IDisposable
{
    private const string SessionName = "NetToolkits-KernelNetwork";

    private const uint EVENT_TRACE_CONTROL_STOP = 1;
    private const uint EVENT_TRACE_CONTROL_QUERY = 0;

    // EVENT_TRACE_REAL_TIME_MODE is 0x00000100; 0x1 is FILE_MODE_SEQUENTIAL and StartTrace rejects the
    // combination with a system logger (ERROR_BAD_ARGUMENTS).
    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
    private const uint EVENT_TRACE_SYSTEM_LOGGER_MODE = 0x02000000;
    private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;

    private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000001;
    private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x00000100;
    private const uint PROCESS_TRACE_MODE_RAW_TIMESTAMP = 0x00001000;

    private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
    private const uint ENABLE_TRACE_PARAMETERS_VERSION_2 = 2;

    private const uint KERNEL_LOGGER_NETWORK = 0x00000001;
    private const uint KERNEL_LOGGER_TCPIP = 0x00000004;

    // Microsoft-Windows-Kernel-Network, the same provider Task Manager uses for its per-process
    // network column. Handling only 10/11 (IPv4 TCP) used to hide every IPv6 and UDP talker, which
    // is why Task Manager showed traffic for processes that stayed at 0 B/s here.
    private const ushort TcpSendV4 = 10;
    private const ushort TcpRecvV4 = 11;
    private const ushort TcpSendV6 = 26;
    private const ushort TcpRecvV6 = 27;
    private const ushort UdpSendV4 = 42;
    private const ushort UdpRecvV4 = 43;
    private const ushort UdpSendV6 = 58;
    private const ushort UdpRecvV6 = 59;

    private static bool IsTrafficEvent(ushort id) =>
        id is TcpSendV4 or TcpRecvV4 or TcpSendV6 or TcpRecvV6
            or UdpSendV4 or UdpRecvV4 or UdpSendV6 or UdpRecvV6;

    private static bool IsReceive(ushort id) =>
        id is TcpRecvV4 or TcpRecvV6 or UdpRecvV4 or UdpRecvV6;

    /// <summary>Only TCP events feed the per-port table used to move proxy traffic to its client.</summary>
    private static bool IsTcpEvent(ushort id) => id is TcpSendV4 or TcpRecvV4 or TcpSendV6 or TcpRecvV6;

    private const int ERROR_ALREADY_EXISTS = 183;
    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_INVALID_PARAMETER = 87;
    private const int ERROR_WMI_INSTANCE_NOT_FOUND = 4201;
    private const int ERROR_NOT_FOUND = 1168;

    private static readonly Guid NetRuntime = new("7dd42a49-5329-4832-8dfd-43d979153a88");

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public ushort EventDescriptorId;
        public byte EventDescriptorVersion;
        public byte EventDescriptorChannel;
        public byte EventDescriptorLevel;
        public byte EventDescriptorOpcode;
        public ushort EventDescriptorTask;
        public ulong EventDescriptorKeyword;
        public ulong ActivityId;
        public uint UserContext;
        public uint ProcessorTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BUFFER_CONTEXT
    {
        public ushort ProcessorIndex;
        public ushort LoggerId;
        public ushort Flags1;
        public ushort Flags2;
        public ulong Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public long TimeZoneData;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_LOGFILE
    {
        public IntPtr LogFileName;
        public IntPtr LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        // CurrentEvent + LogfileHeader + BufferCallback + BufferSize/Filled/EventsLost occupy
        // sizeof(EVENT_RECORD) + sizeof(TRACE_LOGFILE_HEADER) + 8 + 12 (+4 padding) bytes.
        // Keeping them as raw storage avoids depending on the exact layout of those nested structs.
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 200)]
        public byte[] Reserved;
        public IntPtr EventCallback;
        public byte IsKernelTrace;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENABLE_TRACE_PARAMETERS
    {
        public uint Version;
        public uint EnableProperty;
        public uint ControlFlags;
        public Guid SourceId;
        public IntPtr EnableFilterDesc;
        public uint FilterDescCount;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int ControlTraceW(ulong sessionHandle, string? sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int EnableTraceEx2(ulong sessionHandle, ref Guid providerId, uint controlCode, byte level, ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr OpenTraceW(IntPtr logFile);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int ProcessTrace([In] IntPtr[] handleArray, int handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int CloseTrace(ulong traceHandle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? host, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAll, ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public int PrivilegeCount;
        public long Luid;
        public int Attributes;
    }

    private static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x28 /*TOKEN_ADJUST_PRIVILEGES|TOKEN_QUERY*/, out IntPtr token)) return;
        try
        {
            if (!LookupPrivilegeValueW(null, name, out long luid)) return;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 0x2 /*SE_PRIVILEGE_ENABLED*/ };
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private ulong _sessionHandle;
    private ulong _traceHandle;
    private IntPtr _properties;
    private IntPtr[]? _traceArray;
    private Thread? _traceThread;
    private const int LoggerNameOffset = sizeof(long) + sizeof(long) + sizeof(long) + sizeof(int) + sizeof(int);
    public static uint LoggerId { get; private set; }
    private BufferCallback _bufferCallbackDelegate = null!;
    private IntPtr _bufferCallbackPtr;
    private int _buffersWithEvents;
    private delegate bool BufferCallback(IntPtr logFile);
    private EventCallbackDelegate? _callbackDelegate;
    private IntPtr _callbackPtr;
    private bool _started;
    private volatile bool _stopping;

    private readonly object _lock = new();
    private readonly Dictionary<int, long> _rx = new();
    private readonly Dictionary<int, long> _tx = new();
    private readonly Dictionary<(int pid, int port), long> _connRx = new();
    private readonly Dictionary<(int pid, int port), long> _connTx = new();
    private long _events;
    private long _dropped;

    public bool IsRunning => _started && !_stopping;
    public long EventsSeen => Interlocked.Read(ref _events);
    public int BuffersWithEvents => _buffersWithEvents;
    public string? LastError { get; private set; }
    public int ProviderCount { get; private set; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventCallbackDelegate(IntPtr eventRecord);

    public bool Start()
    {
        LastError = null;
        EnablePrivilege("SeDebugPrivilege");
        EnablePrivilege("SeSystemProfilePrivilege");
        ProcInfo.EnableDebugPrivilege();

        lock (_lock)
        {
            _rx.Clear();
            _tx.Clear();
            _connRx.Clear();
            _connTx.Clear();
            _events = 0;
            _dropped = 0;
        }

        // Remove a leftover session from a previous (crashed) run.
        TryStopExistingSession();

        int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + 2048;
        _properties = Marshal.AllocHGlobal(propsSize);
        try
        {
            FillProperties(_properties, propsSize, EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_SYSTEM_LOGGER_MODE);

            int rc = StartTraceW(out _sessionHandle, SessionName, _properties);
            if (rc != 0)
            {
                App.Log($"ETW StartTrace rc=0x{rc:X8} session={SessionName} size={propsSize} structSize={Marshal.SizeOf<EVENT_TRACE_PROPERTIES>()} wnode={Marshal.SizeOf<WNODE_HEADER>()} logmode=0x{EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_SYSTEM_LOGGER_MODE:X}");
                LastError = DescribeError(rc);
                return false;
            }

            int providers = 0;
            Guid rt = NetRuntime;
            // EnableTraceEx2 needs the handle returned by StartTraceW; zeroing it first made the call
            // The provider GUID must be passed by reference; passing a string produced 0xA1 as well.
            int rc2 = EnableTraceEx2(_sessionHandle, ref rt, EVENT_CONTROL_CODE_ENABLE_PROVIDER, 5 /*TRACE_LEVEL_VERBOSE: kernel network events are verbose*/, KERNEL_LOGGER_NETWORK | KERNEL_LOGGER_TCPIP, 0, 0, IntPtr.Zero);
            if (rc2 != 0)
            {
                App.Log($"ETW EnableTraceEx2 rc=0x{rc2:X8} handle={_sessionHandle}");
                LastError = DescribeError(rc2);
                Stop();
                return false;
            }
            providers = 1;
            ProviderCount = providers;
            // The consumer addresses the session by name from here on.
            _sessionHandle = 0;

            return OpenConsumer();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Stop();
            return false;
        }
        finally
        {
            if (!_started)
            {
                FreeProperties();
            }
        }
    }

    private bool OpenConsumer()
    {
        IntPtr logFile = Marshal.AllocHGlobal(Marshal.SizeOf<EVENT_TRACE_LOGFILE>());
        try
        {
            var lf = new EVENT_TRACE_LOGFILE
            {
                LoggerName = Marshal.StringToHGlobalUni(SessionName),
                ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
                Reserved = new byte[200],
            };
            Marshal.StructureToPtr(lf, logFile, false);

            _callbackDelegate = OnEvent;
            _callbackPtr = Marshal.GetFunctionPointerForDelegate(_callbackDelegate);
            // EventCallback sits right after Reserved, IsKernelTrace padding and Context.
            Marshal.WriteIntPtr(logFile, (int)Marshal.OffsetOf<EVENT_TRACE_LOGFILE>(nameof(EVENT_TRACE_LOGFILE.EventCallback)),
                _callbackPtr);

            IntPtr handle = OpenTraceW(logFile);
            if (handle == IntPtr.Zero || handle.ToInt64() == -1)
            {
                LastError = "无法打开实时跟踪（OpenTrace 失败）";
                Stop();
                return false;
            }
            _traceHandle = (ulong)handle.ToInt64();
            _traceArray = new[] { handle };
            _stopping = false;
            _started = true;
            uint loggerId = 0;
            try
            {
                // LoggerId sits after ProcessTraceMode in EVENT_TRACE_LOGFILE; the provider enable
                // call needs it so the kernel network events reach this consumer.
                loggerId = (uint)Marshal.ReadInt32(logFile, Marshal.SizeOf<IntPtr>() * 2 + 8 + 4);
                LoggerId = loggerId;
                App.Log("ETW consumer opened, loggerId=" + loggerId);
            }
            catch (Exception ex)
            {
                App.Log("ETW loggerId read failed: " + ex.Message);
            }
            _traceThread = new Thread(() =>
            {
                try
                {
                    ProcessTrace(_traceArray!, 1, IntPtr.Zero, IntPtr.Zero);
                }
                catch
                {
                    // Swallowed: the session may be stopped by the user at any time.
                }
            })
            {
                IsBackground = true,
                Name = "NetToolkits-ETW",
            };
            _traceThread.Start();
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Stop();
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(logFile);
        }
    }

    /// <summary>Extracts pid and byte count from one kernel network payload.</summary>
    private void OnEventFromData(ushort id, IntPtr data, int len)
    {
        try
        {
            if (!TryReadPayload(data, len, out int pid, out long size, out int sport, out int dport)) return;

            Interlocked.Increment(ref _events);
            lock (_lock)
            {
                var dict = IsReceive(id) ? _rx : _tx;
                dict.TryGetValue(pid, out long current);
                dict[pid] = current + size;

                int localPort = IsReceive(id) ? dport : sport;
                int remotePort = IsReceive(id) ? sport : dport;
                if (IsTcpEvent(id) && localPort > 0 && remotePort > 0)
                {
                    var conn = (pid, localPort);
                    var connDict = IsReceive(id) ? _connRx : _connTx;
                    connDict.TryGetValue(conn, out long connCurrent);
                    connDict[conn] = connCurrent + size;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("ETW payload parse failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Reads pid/size/ports from a Microsoft-Windows-Kernel-Network payload. Two layouts exist (the
    /// manifest one starts after a FILETIME, the legacy MOF one puts the size first); both are checked
    /// for plausibility so an unknown template can never inject a bogus pid or a huge byte count.
    /// </summary>
    private static bool TryReadPayload(IntPtr data, int len, out int pid, out long size, out int sport, out int dport)
    {
        pid = 0;
        size = 0;
        sport = 0;
        dport = 0;

        if (len >= 56)
        {
            int candidatePid = Marshal.ReadInt32(data, 8);
            long candidateSize = Marshal.ReadInt64(data, 12);
            if (Plausible(candidatePid, candidateSize))
            {
                pid = candidatePid;
                size = candidateSize;
                dport = IpHelper.PortFromNetwork(Marshal.ReadInt32(data, 24));
                sport = IpHelper.PortFromNetwork(Marshal.ReadInt32(data, 28));
                return true;
            }
        }

        if (len >= 32)
        {
            long candidateSize = (uint)Marshal.ReadInt32(data, 0);
            int candidatePid = Marshal.ReadInt32(data, 24);
            if (Plausible(candidatePid, candidateSize))
            {
                pid = candidatePid;
                size = candidateSize;
                dport = IpHelper.PortFromNetwork(Marshal.ReadInt32(data, 8));
                sport = IpHelper.PortFromNetwork(Marshal.ReadInt32(data, 12));
                return true;
            }
        }

        return false;
    }

    private static bool Plausible(int pid, long size) =>
        pid > 0 && pid < 1_000_000 && size > 0 && size <= 512L * 1024 * 1024;
    /// <summary>
    /// Per-buffer callback. In buffer mode we walk the TP_POOL events ourselves; every offset is
    /// computed explicitly so no managed struct layout can be wrong.
    /// </summary>
    private static byte[] ReadAt(IntPtr ptr, int offset, int count)
    {
        var buffer = new byte[count];
        Marshal.Copy(IntPtr.Add(ptr, offset), buffer, 0, count);
        return buffer;
    }

    private bool OnBuffer(IntPtr logFile)
    {
        try
        {
            // Buffer mode: EVENT_TRACE_LOGFILE.Filled holds the byte count of this buffer; each
            // record is a TP_POOL EVENT_TRACE block with a 12 byte header (Type 10=SEND, 11=RECV).
            int buffersRead = Marshal.ReadInt32(logFile, 24);
            int filled = Marshal.ReadInt32(logFile, 348);
            if (filled <= 0) return !_stopping;
            IntPtr data = Marshal.ReadIntPtr(logFile, 352);
            if (data == IntPtr.Zero) return !_stopping;

            int offset = 0;
            int parsed = 0;
            while (offset + 12 <= filled)
            {
                int blockSize = (int)(int)BitConverter.ToUInt32(ReadAt(data, offset, 4), 0);
                int type = (int)(int)BitConverter.ToUInt16(ReadAt(data, offset + 10, 2), 0);
                if (blockSize < 12 || offset + blockSize > filled) break;
                if (IsTrafficEvent((ushort)type))
                {
                    // Payload follows the EVENT_TRACE header; skip the WMI MOF header (variable).
                    OnEventFromData((ushort)type, data + offset + 12, blockSize - 12);
                    parsed++;
                }
                offset += blockSize;
            }

            Interlocked.Add(ref _events, parsed);
            if (parsed > 0) Interlocked.Increment(ref _buffersWithEvents);
            return !_stopping;
        }
        catch (Exception ex)
        {
            App.Log("ETW buffer callback failed: " + ex.Message);
            return false;
        }
    }

    private void OnEvent(IntPtr recordPtr)
    {
        try
        {
            EVENT_RECORD record = *(EVENT_RECORD*)recordPtr;
            ushort id = record.EventHeader.EventDescriptorId;
            if (!IsTrafficEvent(id)) return;
            if (!TryReadPayload(record.UserData, record.UserDataLength, out int pid, out long size,
                    out int sport, out int dport)) return;

            Interlocked.Increment(ref _events);
            lock (_lock)
            {
                var dict = IsReceive(id) ? _rx : _tx;
                dict.TryGetValue(pid, out long current);
                dict[pid] = current + size;

                // Connection level counters let us move traffic of local proxy helpers back to the
                // application that actually connected to them.
                int localPort = IsReceive(id) ? dport : sport;
                int remotePort = IsReceive(id) ? sport : dport;
                if (IsTcpEvent(id) && localPort > 0 && remotePort > 0)
                {
                    var conn = (pid, localPort);
                    var connDict = IsReceive(id) ? _connRx : _connTx;
                    connDict.TryGetValue(conn, out long connCurrent);
                    connDict[conn] = connCurrent + size;
                }
            }
        }
        catch
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    /// <summary>Atomically takes the accumulated per-pid byte counters.</summary>
    public (Dictionary<int, long> rx, Dictionary<int, long> tx) Take()
    {
        lock (_lock)
        {
            var rx = new Dictionary<int, long>(_rx);
            var tx = new Dictionary<int, long>(_tx);
            _rx.Clear();
            _tx.Clear();
            return (rx, tx);
        }
    }

    /// <summary>Atomically takes both process level and connection level byte counters.</summary>
    public (Dictionary<int, long> rx, Dictionary<int, long> tx, Dictionary<(int pid, int port), long> connRx, Dictionary<(int pid, int port), long> connTx) TakeDetailed()
    {
        lock (_lock)
        {
            var rx = new Dictionary<int, long>(_rx);
            var tx = new Dictionary<int, long>(_tx);
            var connRx = new Dictionary<(int, int), long>(_connRx);
            var connTx = new Dictionary<(int, int), long>(_connTx);
            _rx.Clear();
            _tx.Clear();
            _connRx.Clear();
            _connTx.Clear();
            return (rx, tx, connRx, connTx);
        }
    }

    public void Stop()
    {
        if (_stopping) return;
        _stopping = true;
        try
        {
            if (_traceHandle != 0)
            {
                CloseTrace(_traceHandle);
                _traceHandle = 0;
                // ProcessTrace returns once the consumer is closed.
                try { _traceThread?.Join(2000); } catch { }
            }
        }
        catch { }

        try
        {
            IntPtr props = _properties != IntPtr.Zero ? _properties : Marshal.AllocHGlobal(Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + 2048);
            try
            {
                FillProperties(props, Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + 2048, EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_SYSTEM_LOGGER_MODE);
                ControlTraceW(0, SessionName, props, EVENT_TRACE_CONTROL_STOP);
            }
            finally
            {
                if (props != _properties) Marshal.FreeHGlobal(props);
            }
        }
        catch { }

        FreeProperties();
        _started = false;
    }

    private void FreeProperties()
    {
        if (_properties != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_properties);
            _properties = IntPtr.Zero;
        }
    }

    private static void TryStopExistingSession()
    {
        int size = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + 2048;
        IntPtr props = Marshal.AllocHGlobal(size);
        try
        {
            // Session 0 + name addresses the existing session; a zeroed header is what ControlTrace
            // expects for STOP. Leftovers from a crashed run make StartTrace return ERROR_BAD_ARGUMENTS.
            FillProperties(props, size, 0);
            int rc = ControlTraceW(0, SessionName, props, EVENT_TRACE_CONTROL_STOP);
            if (rc != 0 && rc != ERROR_WMI_INSTANCE_NOT_FOUND && rc != ERROR_NOT_FOUND)
            {
                App.Log($"ETW stop leftover session rc=0x{rc:X8}");
            }
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(props);
        }
    }

    private static void FillProperties(IntPtr buffer, int totalSize, uint logFileMode)
    {
        for (int i = 0; i < Marshal.SizeOf<EVENT_TRACE_PROPERTIES>(); i++) Marshal.WriteByte(buffer, i, 0);
        int structSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        var props = new EVENT_TRACE_PROPERTIES
        {
            Wnode = new WNODE_HEADER
            {
                BufferSize = (uint)totalSize,
                Flags = WNODE_FLAG_TRACED_GUID,
                // QPC timestamps: event times are read as 100 ns ticks from the same counter.
                ClientContext = 1,
            },
            BufferSize = (uint)totalSize,
            MinimumBuffers = 4,
            MaximumBuffers = 64,
            MaximumFileSize = 0,
            LogFileMode = logFileMode,
            FlushTimer = 1,
            EnableFlags = 0,
            AgeLimit = 0,
            LogFileNameOffset = 0,
            LoggerNameOffset = (uint)structSize,
        };
        Marshal.StructureToPtr(props, buffer, false);
        // Logger name immediately after the struct.
        byte[] name = System.Text.Encoding.Unicode.GetBytes(SessionName + "\0");
        Marshal.Copy(name, 0, IntPtr.Add(buffer, structSize), Math.Min(name.Length, totalSize - structSize));
    }

    private static string DescribeError(int rc)
    {
        string hint = rc switch
        {
            ERROR_ACCESS_DENIED => "需要管理员权限才能启动内核网络跟踪",
            ERROR_ALREADY_EXISTS => "跟踪会话已存在，请稍后重试",
            ERROR_INVALID_PARAMETER => "跟踪参数无效（Windows 版本可能不支持）",
            _ => "错误码 0x" + rc.ToString("X8"),
        };
        return hint;
    }

    public void Dispose() => Stop();
}

