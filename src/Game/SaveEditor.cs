using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ForgeTaxTrainer.Game
{
    public sealed class SaveSlot
    {
        public string Path;
        public int Version = 1;
        public string Payload;
        public string Checksum;
        public JsonNode PayloadNode;
        public bool ChecksumOk;
        public DateTime Modified;
    }

    /// <summary>
    /// ForgeTax keeps its run in %LocalLow%\{company}\ForgeTax\Save\run_*.json as
    ///   { version, payload: "<json string>", checksum: base64(sha256(payload utf8)) }
    /// verified against the live save; we patch single fields surgically and re-sign.
    /// </summary>
    public static class SaveEditor
    {
        public static string LocalLow =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");

        public static string FindSaveDir()
        {
            string direct = Path.Combine(LocalLow, "DefaultCompany", "ForgeTax", "Save");
            if (Directory.Exists(direct)) return direct;
            try
            {
                foreach (var co in Directory.GetDirectories(LocalLow))
                {
                    foreach (var pr in Directory.GetDirectories(co))
                    {
                        if (pr.IndexOf("ForgeTax", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string s = Path.Combine(pr, "Save");
                        if (Directory.Exists(s)) return s;
                    }
                }
            }
            catch { }
            return null;
        }

        public static string FindRunSave()
        {
            string dir = FindSaveDir();
            if (dir == null) return null;
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (var f in Directory.GetFiles(dir, "run_*.json"))
            {
                var t = File.GetLastWriteTimeUtc(f);
                if (t > bestTime) { bestTime = t; best = f; }
            }
            return best;
        }

        public static SaveSlot Load(string path = null)
        {
            path = path ?? FindRunSave();
            if (path == null || !File.Exists(path))
                throw new FileNotFoundException("找不到存档文件（run_*.json），请先启动游戏并读取存档一次。");
            string text = File.ReadAllText(path, Encoding.UTF8);
            var node = JsonNode.Parse(text);
            var slot = new SaveSlot
            {
                Path = path,
                Version = node["version"]?.GetValue<int>() ?? 1,
                Payload = node["payload"]?.GetValue<string>(),
                Checksum = node["checksum"]?.GetValue<string>(),
                Modified = File.GetLastWriteTime(path)
            };
            if (slot.Payload == null) throw new InvalidDataException("存档缺少 payload 字段");
            slot.PayloadNode = JsonNode.Parse(slot.Payload);
            slot.ChecksumOk = string.Equals(ComputeChecksum(slot.Payload), slot.Checksum, StringComparison.Ordinal);
            return slot;
        }

        public static string ComputeChecksum(string payload)
        {
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
                return Convert.ToBase64String(h);
            }
        }

        public static string Backup(string path)
        {
            string bak = BackupPath(path);
            File.Copy(path, bak, false);
            return bak;
        }

        private static string BackupPath(string path) =>
            path + ".bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fffffff") + "_" + Guid.NewGuid().ToString("N")[..6];

        public static string Commit(SaveSlot original, string payload)
        {
            string tmp = original.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string bak = BackupPath(original.Path);
            try
            {
                using var file = new FileStream(original.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var reader = new StreamReader(file, Encoding.UTF8);
                var wrapper = JsonNode.Parse(reader.ReadToEnd());
                if (!original.ChecksumOk || wrapper["checksum"]?.GetValue<string>() != original.Checksum ||
                    wrapper["payload"]?.GetValue<string>() != original.Payload)
                    throw new IOException("存档在编辑期间有变化，请重新读取。");
                wrapper["payload"] = payload;
                wrapper["checksum"] = ComputeChecksum(payload);
                File.WriteAllText(tmp, wrapper.ToJsonString(), new UTF8Encoding(false));
                var staged = Load(tmp);
                if (!staged.ChecksumOk || staged.Payload != payload) throw new IOException("写入前复核失败。");
                File.Replace(tmp, original.Path, bak);
                return bak;
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        public static void Write(string path, int version, string payload, string checksum)
        {
            string json = "{\n    \"version\": " + version +
                          ",\n    \"payload\": " + JsonSerializer.Serialize(payload) +
                          ",\n    \"checksum\": " + JsonSerializer.Serialize(checksum) + "\n}";
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Copy(tmp, path, true);
            File.Delete(tmp);
        }

        // ---------- surgical payload patching ----------

        /// <summary>patch a dotted path like "campaign.wallet" or "fov"; literal is a json literal (123.5, true, 7)</summary>
        public static string PatchField(string payload, string dottedPath, string literal)
        {
            var parts = dottedPath.Split('.');
            int rootOpen = payload.IndexOf('{');
            if (rootOpen < 0) throw new InvalidOperationException("payload 不是 JSON 对象");
            int rootClose = FindMatching(payload, rootOpen, '{', '}');
            if (rootClose < 0) throw new InvalidOperationException("payload 根对象未闭合");
            int objStart = rootOpen + 1;
            int objEnd = rootClose;
            // descend
            for (int i = 0; i < parts.Length - 1; i++)
            {
                int keyAt = FindKeyAtDepth(payload, objStart, objEnd, parts[i]);
                if (keyAt < 0) throw new InvalidOperationException("字段不存在: " + string.Join(".", parts, 0, i + 1));
                int valStart = SkipToValue(payload, keyAt);
                if (valStart < 0 || payload[valStart] != '{') throw new InvalidOperationException("不是对象: " + parts[i]);
                int close = FindMatching(payload, valStart, '{', '}');
                if (close < 0) throw new InvalidOperationException("对象未闭合: " + parts[i]);
                objStart = valStart + 1;
                objEnd = close;
            }
            string last = parts[parts.Length - 1];
            int kAt = FindKeyAtDepth(payload, objStart, objEnd, last);
            if (kAt < 0) throw new InvalidOperationException("字段不存在: " + dottedPath);
            int vs = SkipToValue(payload, kAt);
            if (vs < 0) throw new InvalidOperationException("无法解析字段值: " + dottedPath);
            int ve = FindValueEnd(payload, vs);
            if (ve < 0) throw new InvalidOperationException("无法定位字段值结束: " + dottedPath);
            return payload.Substring(0, vs) + literal + payload.Substring(ve);
        }

        /// <summary>find the position of the '"' of a top-level key inside [start,end)</summary>
        private static int FindKeyAtDepth(string s, int start, int end, string key)
        {
            int depth = 0;
            for (int i = start; i < end; i++)
            {
                char c = s[i];
                if (c == '"')
                {
                    int close = FindStringEnd(s, i, end);
                    if (close < 0) return -1;
                    if (depth == 0)
                    {
                        string name = Unescape(s.Substring(i + 1, close - i - 1));
                        if (name == key)
                        {
                            int j = close + 1;
                            while (j < end && char.IsWhiteSpace(s[j])) j++;
                            if (j < end && s[j] == ':') return i;
                        }
                    }
                    i = close;
                    continue;
                }
                if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']') depth--;
            }
            return -1;
        }

        private static int FindStringEnd(string s, int quoteAt, int end)
        {
            for (int i = quoteAt + 1; i < end; i++)
            {
                if (s[i] == '\\') { i++; continue; }
                if (s[i] == '"') return i;
            }
            return -1;
        }

        private static int SkipToValue(string s, int keyQuoteAt)
        {
            int i = keyQuoteAt;
            int close = FindStringEnd(s, i, s.Length);
            if (close < 0) return -1;
            i = close + 1;
            while (i < s.Length && s[i] != ':') i++;
            if (i >= s.Length) return -1;
            i++;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            return i < s.Length ? i : -1;
        }

        private static int FindValueEnd(string s, int valStart)
        {
            char c = s[valStart];
            if (c == '"')
            {
                int e = FindStringEnd(s, valStart, s.Length);
                return e < 0 ? -1 : e + 1;
            }
            if (c == '{' || c == '[')
            {
                int e = FindMatching(s, valStart, c, c == '{' ? '}' : ']');
                return e < 0 ? -1 : e + 1;
            }
            int i = valStart;
            while (i < s.Length && s[i] != ',' && s[i] != '}' && s[i] != ']') i++;
            while (i > valStart && char.IsWhiteSpace(s[i - 1])) i--;
            return i;
        }

        private static int FindMatching(string s, int openAt, char open, char close)
        {
            int depth = 0;
            for (int i = openAt; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"') { int e = FindStringEnd(s, i, s.Length); if (e < 0) return -1; i = e; continue; }
                if (c == open) depth++;
                else if (c == close) { depth--; if (depth == 0) return i; }
            }
            return -1;
        }

        private static string Unescape(string raw)
        {
            if (raw.IndexOf('\\') < 0) return raw;
            try { return JsonSerializer.Deserialize<string>("\"" + raw + "\""); } catch { return raw; }
        }

        // ---------- value helpers ----------

        public static double? GetNumber(JsonNode payload, string dottedPath)
        {
            var n = Walk(payload, dottedPath);
            if (n == null) return null;
            if (n is JsonValue v)
            {
                if (v.TryGetValue<double>(out var d)) return d;
                if (v.TryGetValue<long>(out var l)) return l;
                if (v.TryGetValue<int>(out var i)) return i;
                if (v.TryGetValue<bool>(out var b)) return b ? 1 : 0;
            }
            return null;
        }

        public static JsonNode Walk(JsonNode root, string dottedPath)
        {
            JsonNode cur = root;
            foreach (var part in dottedPath.Split('.'))
            {
                if (cur == null) return null;
                if (cur is JsonArray arr && int.TryParse(part, out int idx))
                    cur = idx >= 0 && idx < arr.Count ? arr[idx] : null;
                else
                    cur = cur[part];
            }
            return cur;
        }

        public static string FormatLiteral(double v, string kind)
        {
            if (kind == "bool") return v != 0 ? "true" : "false";
            if (kind == "int") return ((long)Math.Round(v)).ToString(CultureInfo.InvariantCulture);
            return v.ToString("0.############", CultureInfo.InvariantCulture);
        }
    }
}
