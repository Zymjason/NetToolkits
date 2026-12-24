using System;
using System.Runtime.InteropServices;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>
/// Probes the Windows Filtering Platform. WFP can be opened from user mode to subscribe to network
/// events (connection allow/block with process id), but it deliberately exposes no per-process byte
/// counters - those need a kernel callout driver. So WFP is not used as a traffic source; the probe
/// tells the user why, and confirms whether the engine is reachable at the current privilege level.
/// </summary>
internal static class WfpProbe
{
    private const uint FWPM_SESSION_FLAG_DYNAMIC = 0x00000001;

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(string? serverName, uint authnService,
        IntPtr authIdentity, ref FWPM_SESSION0 session, out IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engineHandle);

    [StructLayout(LayoutKind.Sequential)]
    private struct FWPM_SESSION0
    {
        public Guid SessionKey;
        public uint Flags;
        public uint TxnWaitTimeoutInMSec;
        public uint ProcessId;
        public IntPtr Sid;
        public IntPtr Username;
        public int KernelMode;
    }

    public sealed record Result(bool Available, string Message);

    public static Result Probe()
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            var session = new FWPM_SESSION0 { Flags = FWPM_SESSION_FLAG_DYNAMIC };
            uint status = FwpmEngineOpen0(null, 0 /*RPC_C_AUTHN_WINNT*/, IntPtr.Zero, ref session, out handle);
            if (status == 0)
            {
                return new Result(true,
                    "WFP 引擎可访问（管理员权限）。WFP 用户态只提供连接/放行事件，不含每进程字节数，" +
                    "因此流量统计仍使用内核网络 ETW；WFP 仅用于诊断。");
            }
            return new Result(false,
                $"WFP 引擎不可用（0x{status:X8}）：用户态打开 WFP 需要管理员权限；" +
                "即使打开也不提供字节数，故未采用。");
        }
        catch (DllNotFoundException)
        {
            return new Result(false, "当前系统没有 fwpuclnt.dll，WFP 不可用。");
        }
        catch (Exception ex)
        {
            return new Result(false, "WFP 探测失败：" + ex.Message);
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try { FwpmEngineClose0(handle); } catch { }
            }
        }
    }
}
