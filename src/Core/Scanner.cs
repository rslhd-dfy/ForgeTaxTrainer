using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ForgeTaxTrainer.Core
{
    public enum ScanType { Float, Int, Double, Int64 }

    /// <summary>Value scanner: first scan over committed memory, then repeated refinement.</summary>
    public static class Scanner
    {
        public const int CHUNK = 8 * 1024 * 1024;

        public static unsafe List<long> Scan(ProcessMemory pm, ScanType type, object value, List<long> restrict, bool writableOnly, int maxResults, Action<int> progress = null)
        {
            var results = new List<long>();
            byte[] buf = new byte[CHUNK + 16];
            int elem = ElemSize(type);

            if (restrict != null)
            {
                foreach (var a in restrict)
                {
                    if (Matches(pm, a, type, value)) results.Add(a);
                    if (results.Count >= maxResults) break;
                }
                if (progress != null) progress(100);
                return results;
            }

            var regions = pm.GetRegions();
            long total = 0, done = 0;
            foreach (var r in regions)
                if (IncludeRegion(r, writableOnly)) total += r.Size;

            GCHandle pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try
            {
                IntPtr pBase = pin.AddrOfPinnedObject();
                foreach (var r in regions)
                {
                    if (!IncludeRegion(r, writableOnly)) continue;
                    long off = 0;
                    while (off < r.Size)
                    {
                        int want = (int)Math.Min(CHUNK, r.Size - off);
                        IntPtr read;
                        bool ok = Native.ReadProcessMemory(pm.Handle, (IntPtr)(r.Base + off), (void*)pBase, (IntPtr)want, out read);
                        int got = ok ? (int)read.ToInt64() : 0;
                        if (got > 0)
                        {
                            unsafe
                            {
                                byte* p = (byte*)pBase;
                                int limit = got - elem;
                                for (int i = 0; i <= limit; i += elem)
                                {
                                    if (MatchAt(p + i, type, value))
                                    {
                                        results.Add(r.Base + off + i);
                                        if (results.Count >= maxResults) goto doneAll;
                                    }
                                }
                            }
                        }
                        off += got > 0 ? Math.Max(got, 1) : (CHUNK / 2);
                    }
                    done += r.Size;
                    if (progress != null) progress(total > 0 ? (int)(done * 100 / total) : 100);
                }
            }
            finally { pin.Free(); }
        doneAll:
            if (progress != null) progress(100);
            return results;
        }

        public static byte[] ReadValues(ProcessMemory pm, IEnumerable<long> addrs, ScanType type)
        {
            var list = new List<long>(addrs);
            byte[] outBuf = new byte[list.Count * ElemSize(type)];
            for (int i = 0; i < list.Count; i++)
            {
                byte[] tmp = new byte[8];
                if (pm.ReadBytes(list[i], tmp, ElemSize(type)))
                    Array.Copy(tmp, 0, outBuf, i * ElemSize(type), ElemSize(type));
            }
            return outBuf;
        }

        public static unsafe List<long> ScanBytes(ProcessMemory pm, byte[] pattern, bool writableOnly, int maxResults, Action<int> progress = null)
        {
            var results = new List<long>();
            byte[] buf = new byte[CHUNK + 64];
            var regions = pm.GetRegions();
            GCHandle pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try
            {
                IntPtr pBase = pin.AddrOfPinnedObject();
                unsafe
                {
                    var pat = new ReadOnlySpan<byte>(pattern);
                    foreach (var r in regions)
                    {
                        if (!IncludeRegion(r, writableOnly)) continue;
                        long off = 0;
                        while (off < r.Size)
                        {
                            int want = (int)Math.Min(CHUNK, r.Size - off);
                            IntPtr read;
                            bool ok = Native.ReadProcessMemory(pm.Handle, (IntPtr)(r.Base + off), (void*)pBase, (IntPtr)want, out read);
                            int got = ok ? (int)read.ToInt64() : 0;
                            if (got > 0)
                            {
                                var span = new ReadOnlySpan<byte>((byte*)pBase, got);
                                int searchFrom = 0;
                                while (searchFrom <= span.Length - pat.Length)
                                {
                                    int idx = span.Slice(searchFrom).IndexOf(pat);
                                    if (idx < 0) break;
                                    results.Add(r.Base + off + searchFrom + idx);
                                    if (results.Count >= maxResults) goto doneAll;
                                    searchFrom += idx + pat.Length;
                                }
                            }
                            off += got > 0 ? Math.Max(got - (pat.Length - 1), 1) : (CHUNK / 2);
                        }
                    }
                }
            }
            finally { pin.Free(); }
        doneAll:
            if (progress != null) progress(100);
            return results;
        }

        private static bool IncludeRegion(RegionInfo r, bool writableOnly)
        {
            if (r.State != Native.MEM_COMMIT) return false;
            if (!r.Readable) return false;
            if (writableOnly && !r.Writable) return false;
            if (r.Size < 4) return false;
            return true;
        }

        public static int ElemSize(ScanType t) => t switch
        {
            ScanType.Float => 4,
            ScanType.Int => 4,
            ScanType.Double => 8,
            ScanType.Int64 => 8,
            _ => 4
        };

        private static unsafe bool Matches(ProcessMemory pm, long addr, ScanType type, object value)
        {
            byte[] tmp = new byte[8];
            if (!pm.ReadBytes(addr, tmp, ElemSize(type))) return false;
            unsafe
            {
                fixed (byte* p = tmp) return MatchAt(p, type, value);
            }
        }

        private static unsafe bool MatchAt(byte* p, ScanType type, object value)
        {
            switch (type)
            {
                case ScanType.Float:
                    {
                        float t = Convert.ToSingle(value);
                        float v = *(float*)p;
                        return IsNumericEqual(v, t, 0f);
                    }
                case ScanType.Int:
                    return *(int*)p == Convert.ToInt32(value);
                case ScanType.Double:
                    {
                        double t = Convert.ToDouble(value);
                        double v = *(double*)p;
                        return IsNumericEqual(v, t, 0.0);
                    }
                case ScanType.Int64:
                    return *(long*)p == Convert.ToInt64(value);
            }
            return false;
        }

        private static bool IsNumericEqual(float a, float b, float eps)
        {
            if (float.IsNaN(a) && float.IsNaN(b)) return true;
            if (float.IsNaN(a) || float.IsNaN(b)) return false;
            return a == b || Math.Abs(a - b) <= eps;
        }

        private static bool IsNumericEqual(double a, double b, double eps)
        {
            if (double.IsNaN(a) && double.IsNaN(b)) return true;
            if (double.IsNaN(a) || double.IsNaN(b)) return false;
            return a == b || Math.Abs(a - b) <= eps;
        }

        public static List<long> Refine(ProcessMemory pm, IList<long> prev, ScanType type, object value)
        {
            var results = new List<long>();
            foreach (var a in prev)
            {
                bool keep;
                switch (type)
                {
                    case ScanType.Float: keep = MatchFloat(pm.ReadFloat(a), Convert.ToSingle(value)); break;
                    case ScanType.Int: keep = pm.ReadInt(a) == Convert.ToInt32(value); break;
                    case ScanType.Double: keep = MatchDouble(pm.ReadDouble(a), Convert.ToDouble(value)); break;
                    case ScanType.Int64: keep = pm.ReadLong(a) == Convert.ToInt64(value); break;
                    default: keep = false; break;
                }
                if (keep) results.Add(a);
            }
            return results;
        }

        private static bool MatchFloat(float a, float b)
        {
            if (float.IsNaN(a) && float.IsNaN(b)) return true;
            return a == b;
        }

        private static bool MatchDouble(double a, double b)
        {
            if (double.IsNaN(a) && double.IsNaN(b)) return true;
            return a == b;
        }

        /// <summary>pointer scan: find locations whose 8-byte value points into [target, target+size)</summary>
        public static unsafe List<long> FindPointersTo(ProcessMemory pm, long target, long size, bool writableOnly, int maxResults)
        {
            var results = new List<long>();
            byte[] buf = new byte[CHUNK + 16];
            var regions = pm.GetRegions();
            GCHandle pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try
            {
                IntPtr pBase = pin.AddrOfPinnedObject();
                foreach (var r in regions)
                {
                    if (!IncludeRegion(r, writableOnly)) continue;
                    long off = 0;
                    while (off < r.Size)
                    {
                        int want = (int)Math.Min(CHUNK, r.Size - off);
                        IntPtr read;
                        bool ok = Native.ReadProcessMemory(pm.Handle, (IntPtr)(r.Base + off), (void*)pBase, (IntPtr)want, out read);
                        int got = ok ? (int)read.ToInt64() : 0;
                        if (got > 0)
                        {
                            unsafe
                            {
                                long* p = (long*)pBase;
                                int n = got / 8;
                                for (int i = 0; i < n; i++)
                                {
                                    long v = p[i];
                                    if (v >= target && v < target + size)
                                    {
                                        results.Add(r.Base + off + i * 8);
                                        if (results.Count >= maxResults) return results;
                                    }
                                }
                            }
                        }
                        off += got > 0 ? Math.Max(got, 1) : (CHUNK / 2);
                    }
                }
            }
            finally { pin.Free(); }
            return results;
        }
    }
}
