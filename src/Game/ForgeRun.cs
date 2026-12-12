using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using ForgeTaxTrainer.Core;

namespace ForgeTaxTrainer.Game
{
    internal sealed record RunField(string Label, string SaveKey, int Offset, bool Room = false,
        bool Decimal = false, int Step = 1, int Minimum = 0)
    {
        public override string ToString() => Label;
    }

    // Steam Windows build 27180956. Offsets are from this build's field table.
    internal sealed class ForgeRun
    {
        public static readonly RunField[] Fields = {
            new("金币", "campaign.wallet", 296, Decimal: true, Step: 1000),
            new("剑币", "campaign.swordCredits", 268, Step: 10),
            new("护符次数", "campaign.wardCharges", 260),
            new("回溯次数", "campaign.rewindCharges", 272),
            new("怨念券", "campaign.grudgeTickets", 276),
            new("预言次数", "campaign.oracleCharges", 544),
            new("交付加成", "campaign.deliveryBonus", 112),
            new("补给加成", "campaign.supplyBonus", 116),
            new("剩余订单", "ordersLeft", 752, Room: true),
            new("已交付金额", "delivered", 736, Room: true, Decimal: true, Step: 100),
            new("当前剑价值", null, 744, Room: true, Decimal: true, Step: 100),
            new("当前回合", "campaign.round", 24, Minimum: 1),
            new("合同截止回合", "campaign.contractDeadlineRound", 32, Minimum: 1),
            new("世界树天数", "campaign.worldTreeDays", 76),
            new("商人剧情天数", "campaign.merchantStoryDay", 436)
        };

        private const string SupportedHash = "E706664BC1476637B7C8E28BC4FBDB184A2EE51F24C851D4329986739EDF4162";
        private readonly ProcessMemory memory;
        private readonly long room, roomType, campaign, campaignType, nativeObject;

        private ForgeRun(ProcessMemory pm, long instance, long klass, long state, long stateType)
        {
            memory = pm;
            room = instance;
            roomType = klass;
            campaign = state;
            campaignType = stateType;
            nativeObject = pm.ReadPtr(room + 16);
        }

        private static bool Pointer(long p) => p >= 0x10000 && p < 0x7fffffffffff && (p & 7) == 0;

        public ForgeRun ForSession(ProcessMemory target)
        {
            if (target.Pid != memory.Pid) throw new InvalidOperationException("游戏已重新启动。");
            return new ForgeRun(target, room, roomType, campaign, campaignType);
        }

        // On this build the class name is in the class header. Both names are required
        // even if a type-info usage has not yet been resolved by the engine.
        private static bool Named(ProcessMemory pm, long klass, string name)
        {
            if (!Pointer(klass)) return false;
            var header = new byte[128];
            if (!pm.ReadBytes(klass, header, header.Length)) return false;
            var ascii = System.Text.Encoding.ASCII.GetBytes(name + "\0");
            var found = new byte[ascii.Length];
            for (int i = 0; i < header.Length; i += 8)
            {
                long p = BitConverter.ToInt64(header, i);
                if (p >= 0x10000 && pm.ReadBytes(p, found, found.Length) && found.SequenceEqual(ascii)) return true;
            }
            return false;
        }

        public static ForgeRun Connect(ProcessMemory pm)
        {
            if (pm == null) throw new InvalidOperationException("请先启动 ForgeTax。");
            var module = pm.GetModule("GameAssembly.dll") ?? throw new InvalidOperationException("游戏正在加载，请稍后重试。");
            using (var file = File.OpenRead(module.Path))
            using (var sha = SHA256.Create())
                if (Convert.ToHexString(sha.ComputeHash(file)) != SupportedHash)
                    throw new InvalidOperationException("当前游戏版本与本局面板不匹配。支持 Steam 构建 27180956。");

            // Unity resolves these build-specific type usages when the forge is loaded.
            long roomType = pm.ReadPtr(module.Base + 0x1959fd8);
            long campaignType = pm.ReadPtr(module.Base + 0x1958bd8);
            if (!Named(pm, roomType, "GPT6ForgeRoom"))
                throw new InvalidOperationException("尚未识别到锻造间。进入一局后点“连接本局”。");
            long resolvedCampaign = Named(pm, campaignType, "ForgeCampaign") ? campaignType : 0;
            var matches = new List<ForgeRun>();
            pm.GetRegions(true);
            var hits = Scanner.Scan(pm, ScanType.Int64, roomType, null, true, 16000);
            if (hits.Count == 16000) throw new InvalidOperationException("识别结果过多，请进入锻造间再试。");
            foreach (long addr in hits)
            {
                if (!Pointer(pm.ReadPtr(addr + 16))) continue;
                long state = pm.ReadPtr(addr + 240);
                if (!Pointer(state)) continue;
                long st = pm.ReadPtr(state);
                if (resolvedCampaign != 0 ? st != resolvedCampaign : !Named(pm, st, "ForgeCampaign")) continue;
                var match = new ForgeRun(pm, addr, roomType, state, st);
                if (match.Current) matches.Add(match);
            }
            if (matches.Count != 1) throw new InvalidOperationException(matches.Count == 0
                ? "未找到进行中的锻造间。进入本局后重试。"
                : "检测到多个锻造间，请等待场景切换完成后重试。");
            return matches[0];
        }

        public bool Current =>
            memory.Handle != IntPtr.Zero && memory.ReadPtr(room) == roomType &&
            Pointer(nativeObject) && memory.ReadPtr(room + 16) == nativeObject &&
            memory.ReadPtr(room + 240) == campaign && memory.ReadPtr(campaign) == campaignType &&
            Pointer(memory.ReadPtr(room + 552)) && Pointer(memory.ReadPtr(room + 560)) &&
            memory.ReadInt(campaign + 24) >= 1 && memory.ReadByte(room + 869) == 0;

        public double Read(RunField f)
        {
            if (!Current) throw new InvalidOperationException("本局已切换，请重新连接。");
            long addr = (f.Room ? room : campaign) + f.Offset;
            if (f.Decimal && memory.ReadStruct(addr, out double value) && double.IsFinite(value)) return value;
            if (!f.Decimal && memory.ReadStruct(addr, out int count)) return count;
            throw new IOException("未能读取本局数值。");
        }

        public double Set(RunField f, double value)
        {
            if (!double.IsFinite(value) || value < f.Minimum || value > 1000000000 || (!f.Decimal && value != Math.Truncate(value)))
                throw new ArgumentException("请输入范围内的" + (f.Decimal ? "数值" : "整数") + "（" + f.Minimum + " 至 10 亿）。");
            if (!Current) throw new InvalidOperationException("本局已切换，请重新连接。");
            long addr = (f.Room ? room : campaign) + f.Offset;
            bool ok = f.Decimal ? memory.WriteDouble(addr, value) : memory.WriteInt(addr, checked((int)value));
            if (!ok) throw new IOException("游戏拒绝写入，请以相同的 Windows 用户运行游戏和面板。");
            double actual = Read(f);
            if (actual != value) throw new IOException("游戏已更新此数值，当前为 " + actual + "。");
            return actual;
        }
    }
}
