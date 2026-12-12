using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTaxTrainer.Core;
using ForgeTaxTrainer.Game;

namespace ForgeTaxTrainer.Diag
{
    /// <summary>Headless diagnostic / discovery mode: "ForgeTaxTrainer.exe probe &lt;command&gt; ..."</summary>
    internal static class Probe
    {
        public static string BaseDir => AppDomain.CurrentDomain.BaseDirectory;
        public static string StateFile => Path.Combine(BaseDir, "_probe", "scan.json");
        public static string GameName => Environment.GetEnvironmentVariable("FT_PROC") ?? "ForgeTax";

        public static int Run(string[] a)
        {
            if (a.Length == 0) { Help(); return 1; }
            string cmd = a[0].ToLowerInvariant();
            try
            {
                switch (cmd)
                {
                    case "list": return List(a.Skip(1).ToArray());
                    case "mods": return Mods();
                    case "regions": return Regions();
                    case "scan": return ScanCmd(a.Skip(1).ToArray());
                    case "next": return Next(a.Skip(1).ToArray());
                    case "dump": return Dump(a.Skip(1).ToArray());
                    case "findstr": return FindStr(a.Skip(1).ToArray());
                    case "write": return WriteCmd(a.Skip(1).ToArray());
                    case "watch": return Watch(a.Skip(1).ToArray());
                    case "ptr": return Ptr(a.Skip(1).ToArray());
                    case "save": return SaveDump();
                    case "savetest": return SaveTest(a.Skip(1).ToArray());
                    case "ts": return TsCmd(a.Skip(1).ToArray());
                    case "help":
                    default: Help(); return 1;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR " + ex.GetType().Name + ": " + ex.Message);
                return 2;
            }
        }

        private static void Help()
        {
            Console.WriteLine(@"ForgeTaxTrainer probe commands:
  list                     process + module bases + region summary
  mods                     module list
  regions                  region list (writable only)
  save                     dump current run save campaign fields
  scan <type> <value>      first scan (type: float|int|double|int64)
  next <type> <value>      refine previous scan with current values
  dump <addr> [bytes]      hexdump + float/int annotation
  findstr <text>           find ascii+utf16 string occurrences
  write <type> <addr> <v>  write value
  watch <type> <addrs,...> [secs]  poll addresses
  ptr <addr> [size]        find 8-byte pointers into [addr, addr+size)");
        }

        private static ProcessMemory Open()
        {
            string pidEnv = Environment.GetEnvironmentVariable("FT_PID");
            if (!string.IsNullOrEmpty(pidEnv))
                return ProcessMemory.Open(int.Parse(pidEnv));
            var pm = ProcessMemory.TryOpenByName(GameName);
            if (pm == null) throw new InvalidOperationException("process '" + GameName + "' not running");
            return pm;
        }

        private static int List(string[] a)
        {
            using var pm = Open();
            Console.WriteLine($"process={pm.ProcessName} pid={pm.Pid}");
            var mods = pm.GetModules();
            foreach (var m in mods)
                if (m.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || m.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    Console.WriteLine($"  MOD {m.Name,-28} base=0x{m.Base:X12} size=0x{m.Size:X8}");
            var regs = pm.GetRegions();
            long commit = 0, writable = 0;
            foreach (var r in regs)
            {
                if (r.State != Native.MEM_COMMIT) continue;
                commit += r.Size;
                if (r.Writable) writable += r.Size;
            }
            Console.WriteLine($"regions={regs.Count} committed={commit / (1024.0 * 1024.0):F1}MB writable={writable / (1024.0 * 1024.0):F1}MB");
            Console.WriteLine("save=" + SaveFile("run"));
            return 0;
        }

        private static int Mods()
        {
            using var pm = Open();
            foreach (var m in pm.GetModules()) Console.WriteLine($"0x{m.Base:X12} 0x{m.Size:X8} {m.Name}");
            return 0;
        }

        private static int Regions()
        {
            using var pm = Open();
            foreach (var r in pm.GetRegions())
            {
                if (r.State != Native.MEM_COMMIT || !r.Writable) continue;
                Console.WriteLine($"0x{r.Base:X12}-0x{r.End:X12} size=0x{r.Size:X8} prot=0x{r.Protect:X} type=0x{r.Type:X}");
            }
            return 0;
        }

        private static ScanType ParseType(string s) => s.ToLowerInvariant() switch
        {
            "float" or "f" => ScanType.Float,
            "int" or "i" or "int32" => ScanType.Int,
            "double" or "d" => ScanType.Double,
            "int64" or "long" or "l" => ScanType.Int64,
            _ => throw new ArgumentException("bad type: " + s)
        };

        private static int ScanCmd(string[] a)
        {
            if (a.Length < 2) { Help(); return 1; }
            var type = ParseType(a[0]);
            object val = ParseValue(type, a[1]);
            bool heapOnly = a.Contains("--rw");
            using var pm = Open();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = Scanner.Scan(pm, type, val, null, heapOnly, 500000);
            sw.Stop();
            Console.WriteLine($"type={type} value={val} hits={res.Count} in {sw.ElapsedMilliseconds}ms");
            SaveScan(type, res);
            foreach (var r in res.Take(60)) Console.WriteLine($"  0x{r:X12}   ctx: {Context(pm, r)}");
            return 0;
        }

        private static int Next(string[] a)
        {
            if (a.Length < 2) { Help(); return 1; }
            var type = ParseType(a[0]);
            object val = ParseValue(type, a[1]);
            var prevType = ScanType.Float;
            var prev = LoadScan(out prevType);
            if (prev == null || prev.Count == 0) { Console.WriteLine("no previous scan"); return 1; }
            if (prevType != type) Console.WriteLine($"warning: prev type {prevType} != {type}");
            using var pm = Open();
            var res = Scanner.Refine(pm, prev, type, val);
            Console.WriteLine($"refine {prev.Count} -> {res.Count}");
            SaveScan(type, res);
            foreach (var r in res.Take(80)) Console.WriteLine($"  0x{r:X12}   ctx: {Context(pm, r)}");
            return 0;
        }

        private static string Context(ProcessMemory pm, long addr)
        {
            // show 3 dwords before and after as int/float to help identify structure
            var sb = new StringBuilder();
            for (int k = -2; k <= 2; k++)
            {
                long p = addr + k * 4;
                int iv = pm.ReadInt(p);
                float fv = pm.ReadFloat(p);
                sb.Append($"[{(k == 0 ? "*" : "")}{k}:i={iv} f={fv:G6}] ");
            }
            return sb.ToString();
        }

        private static int Dump(string[] a)
        {
            if (a.Length < 1) { Help(); return 1; }
            long addr = ParseAddr(a[0]);
            int len = a.Length > 1 ? (int)ParseAddr(a[1]) : 256;
            using var pm = Open();
            byte[] buf = new byte[len];
            if (!pm.ReadBytes(addr, buf, len)) { Console.WriteLine("read failed"); return 1; }
            for (int i = 0; i < len; i += 16)
            {
                var sb = new StringBuilder();
                sb.Append($"0x{addr + i:X12}  ");
                for (int j = 0; j < 16 && i + j < len; j++) sb.Append($"{buf[i + j]:X2} ");
                sb.Append(" | ");
                for (int j = 0; j < 16 && i + j < len; j++)
                {
                    byte b = buf[i + j];
                    sb.Append(b >= 32 && b < 127 ? (char)b : '.');
                }
                // annotate 4-byte lanes
                sb.Append("  ");
                for (int j = 0; j + 4 <= 16 && i + j + 4 <= len; j += 4)
                {
                    int iv = BitConverter.ToInt32(buf, i + j);
                    float fv = BitConverter.ToSingle(buf, i + j);
                    sb.Append($"|{iv}/{fv:G4} ");
                }
                Console.WriteLine(sb.ToString());
            }
            return 0;
        }

        private static int FindStr(string[] a)
        {
            if (a.Length < 1) { Help(); return 1; }
            string s = string.Join(" ", a);
            using var pm = Open();
            var ascii = Encoding.UTF8.GetBytes(s);
            var utf16 = Encoding.Unicode.GetBytes(s);
            var r1 = Scanner.ScanBytes(pm, ascii, true, 200);
            var r2 = Scanner.ScanBytes(pm, utf16, true, 200);
            Console.WriteLine($"ascii hits={r1.Count}  utf16 hits={r2.Count}");
            foreach (var r in r1.Take(20)) Console.WriteLine($"  ascii 0x{r:X12} {RegionOf(pm, r)}");
            foreach (var r in r2.Take(20)) Console.WriteLine($"  utf16 0x{r:X12} {RegionOf(pm, r)}");
            return 0;
        }

        private static string RegionOf(ProcessMemory pm, long addr)
        {
            foreach (var r in pm.GetRegions())
                if (addr >= r.Base && addr < r.End)
                {
                    string kind = r.Type == 0x1000000 ? "image" : (r.Type == 0x20000 ? "private" : (r.Type == 0x40000 ? "mapped" : "?"));
                    return $"in [{r.Base:X}-{r.End:X}] {kind} prot=0x{r.Protect:X}";
                }
            return "?";
        }

        private static int WriteCmd(string[] a)
        {
            if (a.Length < 3) { Help(); return 1; }
            var type = ParseType(a[0]);
            long addr = ParseAddr(a[1]);
            using var pm = Open();
            bool ok;
            switch (type)
            {
                case ScanType.Float: ok = pm.WriteFloat(addr, Convert.ToSingle(ParseValue(type, a[2]), CultureInfo.InvariantCulture)); break;
                case ScanType.Int: ok = pm.WriteInt(addr, Convert.ToInt32(ParseValue(type, a[2]))); break;
                case ScanType.Double: ok = pm.WriteDouble(addr, Convert.ToDouble(ParseValue(type, a[2]), CultureInfo.InvariantCulture)); break;
                case ScanType.Int64: ok = pm.WriteLong(addr, Convert.ToInt64(ParseValue(type, a[2]))); break;
                default: ok = false; break;
            }
            Console.WriteLine($"write {type} {a[2]} -> 0x{addr:X} : {ok}");
            return ok ? 0 : 1;
        }

        private static int Watch(string[] a)
        {
            if (a.Length < 2) { Help(); return 1; }
            var type = ParseType(a[0]);
            var addrs = a[1].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ParseAddr).ToArray();
            int secs = a.Length > 2 ? int.Parse(a[2]) : 5;
            using var pm = Open();
            var end = DateTime.UtcNow.AddSeconds(secs);
            while (DateTime.UtcNow < end)
            {
                var sb = new StringBuilder(DateTime.Now.ToString("HH:mm:ss.fff") + "  ");
                foreach (var ad in addrs) sb.Append($"0x{ad:X8}={ReadVal(pm, type, ad)}  ");
                Console.WriteLine(sb.ToString());
                System.Threading.Thread.Sleep(250);
            }
            return 0;
        }

        private static string ReadVal(ProcessMemory pm, ScanType t, long addr) => t switch
        {
            ScanType.Float => pm.ReadFloat(addr).ToString("G9", CultureInfo.InvariantCulture),
            ScanType.Int => pm.ReadInt(addr).ToString(),
            ScanType.Double => pm.ReadDouble(addr).ToString("G17", CultureInfo.InvariantCulture),
            ScanType.Int64 => pm.ReadLong(addr).ToString(),
            _ => "?"
        };

        private static int Ptr(string[] a)
        {
            if (a.Length < 1) { Help(); return 1; }
            long addr = ParseAddr(a[0]);
            long size = a.Length > 1 ? ParseAddr(a[1]) : 0x100;
            using var pm = Open();
            var res = Scanner.FindPointersTo(pm, addr, size, true, 200);
            Console.WriteLine($"pointers into [0x{addr:X},0x{addr + size:X}) = {res.Count}");
            foreach (var r in res.Take(40))
            {
                long baseOf = 0;
                foreach (var m in pm.GetModules())
                    if (r >= m.Base && r < m.Base + m.Size) { baseOf = m.Base; Console.WriteLine($"  0x{r:X12}  module {m.Name}+0x{r - m.Base:X}"); }
                if (baseOf == 0) Console.WriteLine($"  0x{r:X12}  heap  ctx:{Context(pm, r)}");
            }
            return 0;
        }

        private static long ParseAddr(string s)
        {
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return long.Parse(s.Substring(2), NumberStyles.HexNumber);
            return long.Parse(s, CultureInfo.InvariantCulture);
        }

        private static object ParseValue(ScanType t, string s) => t switch
        {
            ScanType.Float => float.Parse(s, CultureInfo.InvariantCulture),
            ScanType.Int => int.Parse(s, CultureInfo.InvariantCulture),
            ScanType.Double => double.Parse(s, CultureInfo.InvariantCulture),
            ScanType.Int64 => long.Parse(s, CultureInfo.InvariantCulture),
            _ => 0
        };

        private static void SaveScan(ScanType type, List<long> addrs)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFile));
            var o = new JsonObject
            {
                ["type"] = type.ToString(),
                ["count"] = addrs.Count,
                ["addrs"] = new JsonArray(addrs.Take(200000).Select(x => (JsonNode)JsonValue.Create("0x" + x.ToString("X"))).ToArray())
            };
            File.WriteAllText(StateFile, o.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        }

        private static List<long> LoadScan(out ScanType type)
        {
            type = ScanType.Float;
            if (!File.Exists(StateFile)) return null;
            var node = JsonNode.Parse(File.ReadAllText(StateFile));
            Enum.TryParse(node["type"].GetValue<string>(), out type);
            var arr = node["addrs"].AsArray();
            var list = new List<long>(arr.Count);
            foreach (var n in arr) list.Add(ParseAddr(n.GetValue<string>()));
            return list;
        }

        public static string SaveFile(string which)
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low", "DefaultCompany", "ForgeTax", "Save");
            if (!Directory.Exists(dir)) return "(save dir not found: " + dir + ")";
            if (which == "settings") return Path.Combine(dir, "settings.json");
            if (which == "codex") return Path.Combine(dir, "codex.json");
            // newest run_*.json
            var f = Directory.GetFiles(dir, "run_*.json").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            return f;
        }

        /// <summary>locate the Unity TimeManager signature and optionally write a timeScale</summary>
        private static int TsCmd(string[] a)
        {
            var s = new LiveSession { TargetName = GameName };
            string pidEnv2 = Environment.GetEnvironmentVariable("FT_PID");
            if (!string.IsNullOrEmpty(pidEnv2)) s.TargetPid = int.Parse(pidEnv2);
            if (!s.Attach()) { Console.WriteLine("attach failed: " + s.LastError); return 1; }
            Console.WriteLine($"attached pid={s.Pm.Pid}");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool ok = s.AutoFindTimeScale(out string detail);
            sw.Stop();
            Console.WriteLine($"locate={ok} in {sw.ElapsedMilliseconds}ms  {detail}");
            if (!ok) { s.Dispose(); return 2; }
            Console.WriteLine($"addr=0x{s.TimeScaleAddr:X} current={s.ReadFloat(s.TimeScaleAddr)}");
            if (a.Length > 0)
            {
                float v = float.Parse(a[0], CultureInfo.InvariantCulture);
                bool w = s.ApplyTimeScale(v);
                Console.WriteLine($"write {v} -> ok={w} now={s.ReadFloat(s.TimeScaleAddr)}");
            }
            s.Dispose();
            return ok ? 0 : 2;
        }

        /// <summary>round-trip test of the save patcher + checksum (never touches the live save)</summary>
        private static int SaveTest(string[] a)
        {
            string src = a.Length > 0 ? a[0] : SaveEditor.FindRunSave();
            string dst = a.Length > 1 ? a[1] : Path.Combine(BaseDir, "_probe", "save_roundtrip.json");
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            var slot = SaveEditor.Load(src);
            Console.WriteLine($"src={src}");
            Console.WriteLine($"src checksum ok={slot.ChecksumOk}");
            string payload = slot.Payload;
            payload = SaveEditor.PatchField(payload, "campaign.wallet", "12345.5");
            payload = SaveEditor.PatchField(payload, "campaign.round", "17");
            payload = SaveEditor.PatchField(payload, "campaign.swordCredits", "999");
            string cs = SaveEditor.ComputeChecksum(payload);
            SaveEditor.Write(dst, slot.Version, payload, cs);
            var v = SaveEditor.Load(dst);
            Console.WriteLine($"dst={dst}");
            Console.WriteLine($"dst checksum ok={v.ChecksumOk}");
            Console.WriteLine("wallet=" + SaveEditor.GetNumber(v.PayloadNode, "campaign.wallet"));
            Console.WriteLine("round=" + SaveEditor.GetNumber(v.PayloadNode, "campaign.round"));
            Console.WriteLine("swordCredits=" + SaveEditor.GetNumber(v.PayloadNode, "campaign.swordCredits"));
            Console.WriteLine("untouched round2=" + SaveEditor.GetNumber(v.PayloadNode, "campaign.contractDeadlineRound")
                              + " merchantDay=" + SaveEditor.GetNumber(v.PayloadNode, "campaign.merchantStoryDay")
                              + " swords=" + (SaveEditor.Walk(v.PayloadNode, "swords") as JsonArray)?.Count);
            Console.WriteLine("payload length old=" + slot.Payload.Length + " new=" + payload.Length);
            return v.ChecksumOk ? 0 : 3;
        }

        private static int SaveDump()
        {
            string f = SaveFile("run");
            if (f == null || !File.Exists(f)) { Console.WriteLine("no run save"); return 1; }
            Console.WriteLine("save=" + f + "  mtime=" + File.GetLastWriteTime(f));
            var node = JsonNode.Parse(File.ReadAllText(f));
            var payload = node["payload"]?.GetValue<string>();
            if (payload == null) { Console.WriteLine("no payload"); return 1; }
            var root = JsonNode.Parse(payload);
            var camp = root["campaign"];
            if (camp == null) { Console.WriteLine("no campaign"); return 1; }
            Console.WriteLine("---- campaign ----");
            foreach (var kv in camp.AsObject())
            {
                if (kv.Key == "Record")
                {
                    foreach (var rk in kv.Value.AsObject()) Console.WriteLine($"  Record.{rk.Key} = {rk.Value?.ToJsonString()}");
                    continue;
                }
                string v = kv.Value?.ToJsonString();
                if (v != null && v.Length > 120) v = v.Substring(0, 120) + "...";
                Console.WriteLine($"  {kv.Key} = {v}");
            }
            Console.WriteLine("---- root ----");
            foreach (var kv in root.AsObject())
            {
                if (kv.Key == "campaign" || kv.Key == "swords" || kv.Key == "relics") continue;
                string v = kv.Value?.ToJsonString();
                if (v != null && v.Length > 120) v = v.Substring(0, 120) + "...";
                Console.WriteLine($"  {kv.Key} = {v}");
            }
            return 0;
        }
    }
}
