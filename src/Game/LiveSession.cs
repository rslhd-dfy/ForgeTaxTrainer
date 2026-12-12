using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using ForgeTaxTrainer.Core;

namespace ForgeTaxTrainer.Game
{
    public sealed class FreezeEntry
    {
        public long Address;
        public ScanType Type;
        public double Value;
        public bool Enabled = true;
        public string Note = "";
        public string Describe() =>
            $"0x{Address:X8} {Type} = " + (Type == ScanType.Int ? ((long)Value).ToString() : Value.ToString("G6", CultureInfo.InvariantCulture))
            + (Enabled ? "" : " (off)") + (string.IsNullOrEmpty(Note) ? "" : "  " + Note);
    }

    public sealed class LiveSession : IDisposable
    {
        public ProcessMemory Pm { get; private set; }
        public string LastError { get; private set; } = "";
        public bool Attached => Pm != null;
        public string TargetName = "ForgeTax";
        public int TargetPid = 0;

        public long TimeScaleAddr = 0;
        public long TimeManagerSlot;
        public string TimeScaleNote = "";
        public double WantedTimeScale = 1.0;
        public bool TimeScaleFreeze = false;

        public readonly List<FreezeEntry> Freezes = new List<FreezeEntry>();

        public bool Attach()
        {
            if (Pm != null) return true;
            try
            {
                ProcessMemory pm;
                if (TargetPid > 0)
                {
                    pm = ProcessMemory.Open(TargetPid);
                }
                else
                {
                    pm = ProcessMemory.TryOpenByName(TargetName);
                }
                if (pm == null)
                {
                    LastError = "未找到 " + TargetName + ".exe 进程";
                    return false;
                }
                Pm = pm;
                LastError = "";
                TimeScaleAddr = 0;
                TimeScaleNote = "";
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return false;
            }
        }

        public void Detach()
        {
            Freezes.Clear();
            TimeScaleFreeze = false;
            WantedTimeScale = 1.0;
            if (Pm != null) { Pm.Dispose(); Pm = null; }
            TimeScaleAddr = 0;
            TimeScaleNote = "";
            TimeManagerSlot = 0;
        }

        public void Dispose() => Detach();

        public float ReadFloat(long addr) => Pm?.ReadFloat(addr) ?? float.NaN;

        /// <summary>
        /// Locate Unity's TimeManager timeScale: the struct starts with
        ///   float m_TimeScale (1.0f), float m_FixedTimestep (0.02f), float m_MaximumDeltaTime (0.33333334f)
        /// which is a very stable 12 byte signature across Unity versions.
        /// </summary>
        public bool AutoFindTimeScale(out string detail)
        {
            var candidate = FindSpeedCandidate(Pm);
            TimeScaleAddr = candidate.Address;
            TimeManagerSlot = candidate.Slot;
            detail = TimeScaleNote = candidate.Note;
            TimeScaleFreeze = false;
            return TimeScaleAddr != 0;
        }

        public static (long Address, long Slot, string Note) FindSpeedCandidate(ProcessMemory pm)
        {
            if (pm == null) return (0, 0, "尚未连接 ForgeTax");
            var engine = pm.GetModule("UnityPlayer.dll");
            if (engine == null) return (0, 0, "等待游戏引擎加载");
            using var file = File.OpenRead(engine.Path);
            using var sha = SHA256.Create();
            if (Convert.ToHexString(sha.ComputeHash(file)) != "9471CE5CA6316CAC1C9EFA43784AFDA9B9D66BB739ACF381BF2A9BDF2C07B7A2")
                return (0, 0, "当前引擎版本尚未适配速度功能");
            // This engine's registered Time.get_timeScale reads this singleton field.
            long slot = engine.Base + 0x2275488;
            long owner = pm.ReadPtr(slot);
            if (owner < 0x10000 || (owner & 7) != 0) return (0, 0, "时间管理器尚未就绪");
            long address = owner + 0x1b4;
            float speed = pm.ReadFloat(address);
            return float.IsFinite(speed) && speed >= 0 && speed <= 100
                ? (address, slot, "已识别游戏引擎速度")
                : (0, 0, "未能读取游戏速度");
        }

        public bool ApplyTimeScale(double value)
        {
            if (Pm == null || TimeScaleAddr == 0 || TimeManagerSlot == 0 ||
                Pm.ReadPtr(TimeManagerSlot) + 0x1b4 != TimeScaleAddr) return false;
            return Pm.WriteFloat(TimeScaleAddr, (float)value);
        }

        public void Tick()
        {
            if (Pm == null) return;
            if (TimeScaleFreeze && TimeScaleAddr != 0)
                TimeScaleFreeze = ApplyTimeScale(WantedTimeScale);
            foreach (var f in Freezes)
            {
                if (!f.Enabled) continue;
                switch (f.Type)
                {
                    case ScanType.Float: Pm.WriteFloat(f.Address, (float)f.Value); break;
                    case ScanType.Int: Pm.WriteInt(f.Address, (int)Math.Round(f.Value)); break;
                    case ScanType.Double: Pm.WriteDouble(f.Address, f.Value); break;
                    case ScanType.Int64: Pm.WriteLong(f.Address, (long)Math.Round(f.Value)); break;
                }
            }
        }

        public bool ProcessRunning()
        {
            if (Pm == null) return false;
            return Pm.IsAlive();
        }
    }
}
