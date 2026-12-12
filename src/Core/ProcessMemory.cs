using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ForgeTaxTrainer.Core
{
    public sealed class ModuleInfo
    {
        public string Name;
        public string Path;
        public long Base;
        public long Size;
        public override string ToString() => $"{Name} base=0x{Base:X} size=0x{Size:X}";
    }

    public sealed class RegionInfo
    {
        public long Base;
        public long Size;
        public uint State;
        public uint Protect;
        public uint Type;
        public bool Readable =>
            (Protect & Native.PAGE_GUARD) == 0 &&
            (Protect & Native.PAGE_NOACCESS) == 0;
        public bool Writable =>
            Readable && ((Protect & Native.PAGE_READWRITE) != 0 || (Protect & Native.PAGE_WRITECOPY) != 0 ||
                         (Protect & Native.PAGE_EXECUTE_READWRITE) != 0 || (Protect & Native.PAGE_EXECUTE_WRITECOPY) != 0);
        public long End => Base + Size;
    }

    public sealed class ProcessMemory : IDisposable
    {
        public IntPtr Handle;
        public int Pid;
        public string ProcessName;

        private readonly List<RegionInfo> _regions = new List<RegionInfo>();
        private bool _regionsLoaded;

        public static ProcessMemory Open(int pid, bool writable = true)
        {
            uint access = Native.PROCESS_QUERY_INFORMATION | Native.PROCESS_VM_READ;
            if (writable) access |= Native.PROCESS_VM_WRITE | Native.PROCESS_VM_OPERATION;
            IntPtr h = Native.OpenProcess(access, false, pid);
            if (h == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 5)
                    throw new UnauthorizedAccessException($"找到游戏进程 (PID {pid})，但权限不足（错误 5），请右键以管理员身份运行修改器。");
                throw new InvalidOperationException($"OpenProcess(pid={pid}) failed, Win32Error={err}");
            }
            var pm = new ProcessMemory { Handle = h, Pid = pid };
            string imagePath = QueryImagePath(h);
            if (!string.IsNullOrEmpty(imagePath))
            {
                pm.ProcessName = Path.GetFileNameWithoutExtension(imagePath);
            }
            else
            {
                try { using var p = Process.GetProcessById(pid); pm.ProcessName = p.ProcessName; }
                catch { pm.ProcessName = "?"; }
            }
            return pm;
        }

        private static string QueryImagePath(IntPtr hProcess)
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return Native.QueryFullProcessImageNameW(hProcess, 0, sb, ref size) ? sb.ToString() : null;
        }

        private static string TryQueryImagePathByPid(int pid)
        {
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try { return QueryImagePath(h); }
            finally { Native.CloseHandle(h); }
        }

        public bool IsAlive()
        {
            return Handle != IntPtr.Zero && Native.GetExitCodeProcess(Handle, out uint code) && code == Native.STILL_ACTIVE;
        }

        private static readonly Dictionary<int, (string Exe, bool IsGame)> _pidDirCache = new Dictionary<int, (string, bool)>();

        private static bool HasForgeTaxDataSibling(int pid, string exe)
        {
            if (_pidDirCache.TryGetValue(pid, out var cached) &&
                string.Equals(cached.Exe, exe, StringComparison.OrdinalIgnoreCase))
            {
                return cached.IsGame;
            }
            if (_pidDirCache.Count > 512) _pidDirCache.Clear();
            bool match = false;
            string img = TryQueryImagePathByPid(pid);
            if (!string.IsNullOrEmpty(img))
            {
                string dir = Path.GetDirectoryName(img);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(Path.Combine(dir, "ForgeTax_Data")))
                    match = true;
            }
            _pidDirCache[pid] = (exe, match);
            return match;
        }

        public static ProcessMemory TryOpenByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            int selfPid = Environment.ProcessId;
            var candidatePids = new List<int>();
            var seen = new HashSet<int>();

            void AddPid(int pid)
            {
                if (pid > 0 && pid != selfPid && seen.Add(pid)) candidatePids.Add(pid);
            }

            // 1. Standard .NET enumeration
            try
            {
                var procs = Process.GetProcessesByName(name);
                foreach (var p in procs)
                {
                    using (p)
                    {
                        try { if (!p.HasExited) AddPid(p.Id); }
                        catch { AddPid(p.Id); }
                    }
                }
            }
            catch { }

            // 2. Win32 Toolhelp snapshot fallback (exact exe name, prefix match, or sibling ForgeTax_Data)
            IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPPROCESS, 0);
            if (snap != IntPtr.Zero && snap != (IntPtr)(-1))
            {
                try
                {
                    var pe = new Native.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf(typeof(Native.PROCESSENTRY32W)) };
                    string expectedExe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
                    bool isForgeTax = string.Equals(name, "ForgeTax", StringComparison.OrdinalIgnoreCase);
                    if (Native.Process32FirstW(snap, ref pe))
                    {
                        do
                        {
                            int pid = (int)pe.th32ProcessID;
                            if (pid <= 0 || pid == selfPid || seen.Contains(pid)) continue;
                            string exe = pe.szExeFile ?? "";
                            if (string.Equals(exe, expectedExe, StringComparison.OrdinalIgnoreCase))
                            {
                                AddPid(pid);
                                continue;
                            }
                            if (isForgeTax)
                            {
                                if (exe.StartsWith("ForgeTax", StringComparison.OrdinalIgnoreCase) &&
                                    !exe.StartsWith("ForgeTaxTrainer", StringComparison.OrdinalIgnoreCase))
                                {
                                    AddPid(pid);
                                    continue;
                                }
                                if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                                    exe.StartsWith("UnityCrashHandler", StringComparison.OrdinalIgnoreCase) ||
                                    exe.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                if (HasForgeTaxDataSibling(pid, exe))
                                {
                                    AddPid(pid);
                                }
                            }
                        } while (Native.Process32NextW(snap, ref pe));
                    }
                }
                finally { Native.CloseHandle(snap); }
            }

            Exception accessError = null;
            foreach (int pid in candidatePids)
            {
                try
                {
                    var pm = Open(pid);
                    if (pm.IsAlive()) return pm;
                    pm.Dispose();
                }
                catch (UnauthorizedAccessException ex)
                {
                    accessError ??= ex;
                }
                catch
                {
                    // Candidate exited or transiently unavailable; try next.
                }
            }
            if (accessError != null) throw accessError;
            return null;
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) { Native.CloseHandle(Handle); Handle = IntPtr.Zero; }
        }

        public unsafe bool ReadBytes(long addr, byte[] buf, int offset, int count)
        {
            if (count <= 0) return true;
            IntPtr read;
            fixed (byte* p = &buf[offset])
                return Native.ReadProcessMemory(Handle, (IntPtr)addr, p, (IntPtr)count, out read) && read.ToInt64() == count;
        }

        public bool ReadBytes(long addr, byte[] buf, int count) => ReadBytes(addr, buf, 0, count);

        public unsafe bool WriteBytes(long addr, byte[] buf, int count)
        {
            if (count <= 0) return true;
            IntPtr written;
            bool ok;
            fixed (byte* p = buf)
                ok = Native.WriteProcessMemory(Handle, (IntPtr)addr, p, (IntPtr)count, out written);
            if (ok && written.ToInt64() == count) return true;
            // retry once after lifting protection
            uint old;
            if (Native.VirtualProtectEx(Handle, (IntPtr)addr, (IntPtr)count, Native.PAGE_EXECUTE_READWRITE, out old))
            {
                fixed (byte* p = buf)
                    ok = Native.WriteProcessMemory(Handle, (IntPtr)addr, p, (IntPtr)count, out written);
                Native.VirtualProtectEx(Handle, (IntPtr)addr, (IntPtr)count, old, out _);
                return ok && written.ToInt64() == count;
            }
            return false;
        }

        public unsafe bool Write(long addr, byte[] data) => WriteBytes(addr, data, data.Length);

        public unsafe bool ReadRaw(long addr, void* data, int count)
        {
            IntPtr read;
            return Native.ReadProcessMemory(Handle, (IntPtr)addr, data, (IntPtr)count, out read) && read.ToInt64() == count;
        }

        public unsafe bool WriteRaw(long addr, void* data, int count)
        {
            IntPtr written;
            return Native.WriteProcessMemory(Handle, (IntPtr)addr, data, (IntPtr)count, out written) && written.ToInt64() == count;
        }

        public unsafe bool ReadStruct<T>(long addr, out T value) where T : unmanaged
        {
            T tmp = default;
            bool ok = ReadRaw(addr, &tmp, sizeof(T));
            value = tmp;
            return ok;
        }

        public unsafe T ReadStructOr<T>(long addr, T fallback) where T : unmanaged
            => ReadStruct(addr, out T v) ? v : fallback;

        public unsafe bool WriteStruct<T>(long addr, T value) where T : unmanaged
        {
            T tmp = value;
            return WriteRaw(addr, &tmp, sizeof(T));
        }

        public float ReadFloat(long addr) => ReadStructOr(addr, float.NaN);
        public int ReadInt(long addr) => ReadStructOr(addr, int.MinValue);
        public long ReadLong(long addr) => ReadStructOr(addr, long.MinValue);
        public double ReadDouble(long addr) => ReadStructOr(addr, double.NaN);
        public byte ReadByte(long addr) => ReadStructOr(addr, (byte)0);
        public bool ReadBool(long addr) => ReadStructOr(addr, (byte)0) != 0;
        public long ReadPtr(long addr) => ReadStructOr(addr, 0L);

        public bool WriteFloat(long addr, float v) => WriteStruct(addr, v);
        public bool WriteInt(long addr, int v) => WriteStruct(addr, v);
        public bool WriteLong(long addr, long v) => WriteStruct(addr, v);
        public bool WriteDouble(long addr, double v) => WriteStruct(addr, v);
        public bool WriteByte(long addr, byte v) => WriteStruct(addr, v);

        /// <summary>read a null terminated ascii/utf8 string from target</summary>
        public string ReadCString(long addr, int max = 256)
        {
            var buf = new byte[max];
            int n = 0;
            for (int i = 0; i < max; i += 64)
            {
                int chunk = Math.Min(64, max - i);
                if (!ReadBytes(addr + i, buf, i, chunk)) break;
                int zero = Array.IndexOf(buf, (byte)0, i, chunk);
                if (zero >= 0) { n = zero; break; }
                n = i + chunk;
            }
            return Encoding.UTF8.GetString(buf, 0, n);
        }

        public List<ModuleInfo> GetModules()
        {
            var list = new List<ModuleInfo>();
            IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPMODULE | Native.TH32CS_SNAPMODULE32, (uint)Pid);
            if (snap == IntPtr.Zero || snap == (IntPtr)(-1)) return list;
            try
            {
                var me = new Native.MODULEENTRY32W();
                me.dwSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.MODULEENTRY32W));
                if (Native.Module32FirstW(snap, ref me))
                {
                    do
                    {
                        list.Add(new ModuleInfo { Name = me.szModule, Path = me.szExePath, Base = me.modBaseAddr.ToInt64(), Size = me.modBaseSize });
                    } while (Native.Module32NextW(snap, ref me));
                }
            }
            finally { Native.CloseHandle(snap); }
            return list;
        }

        public ModuleInfo GetModule(string name)
        {
            foreach (var m in GetModules())
                if (string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)) return m;
            return null;
        }

        public List<RegionInfo> GetRegions(bool reload = false)
        {
            if (_regionsLoaded && !reload) return _regions;
            _regions.Clear();
            long addr = 0x10000;
            long max = 0x7FFFFFFF0000L;
            var mbi = new Native.MEMORY_BASIC_INFORMATION64();
            int size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.MEMORY_BASIC_INFORMATION64));
            while (addr < max)
            {
                if (Native.VirtualQueryEx(Handle, (IntPtr)addr, out mbi, (IntPtr)size) == IntPtr.Zero) break;
                if (mbi.RegionSize == 0) break;
                _regions.Add(new RegionInfo
                {
                    Base = (long)mbi.BaseAddress,
                    Size = (long)mbi.RegionSize,
                    State = mbi.State,
                    Protect = mbi.Protect,
                    Type = mbi.Type
                });
                long next = (long)(mbi.BaseAddress + mbi.RegionSize);
                if (next <= addr) break;
                addr = next;
            }
            _regionsLoaded = true;
            return _regions;
        }
    }
}
