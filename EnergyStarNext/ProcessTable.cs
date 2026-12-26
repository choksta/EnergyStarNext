using System.Runtime.InteropServices;

namespace EnergyStarNext;

internal readonly record struct ProcInfo(int Pid, int ParentPid, string Name);

internal static class ProcessTable
{
    private const uint TH32CS_SNAPPROCESS = 0x2;

    /// <summary>一次 Toolhelp 快照拿到 pid / ppid / exe，名字统一小写。失败返回空表，不抛异常。</summary>
    public static List<ProcInfo> Snapshot()
    {
        var list = new List<ProcInfo>(256);
        IntPtr snap = Native.CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return list;
        try
        {
            var e = new Native.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<Native.PROCESSENTRY32W>() };
            if (Native.Process32FirstW(snap, ref e))
            {
                do
                {
                    string name = (e.szExeFile ?? "").ToLowerInvariant();
                    if (name.Length > 0) list.Add(new ProcInfo((int)e.th32ProcessID, (int)e.th32ParentProcessID, name));
                    e.dwSize = (uint)Marshal.SizeOf<Native.PROCESSENTRY32W>();
                } while (Native.Process32NextW(snap, ref e));
            }
        }
        finally { Native.CloseHandle(snap); }
        return list;
    }
}
