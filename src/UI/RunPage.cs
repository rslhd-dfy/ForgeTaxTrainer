using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using ForgeTaxTrainer.Core;
using ForgeTaxTrainer.Game;

namespace ForgeTaxTrainer.UI
{
    internal sealed partial class PanelForm
    {
        private Label _runStatus, _currentLabel, _actionStatus;
        private ComboBox _field;
        private NumericUpDown _amount;
        private UiButton _connect, _add, _apply;
        private RunField Selected => _field.SelectedItem as RunField;

        private void BuildRunPage()
        {
            var page = _pages[0];
            int w = ClientSize.Width - Pad * 2;
            _runStatus = Lbl(page, "启动游戏并进入锻造间，即可连接本局。", Pad, 14, w, 38, Theme.Font);
            _connect = Btn(page, "连接本局", Pad, 56, 120, true, async (_, _) => await ConnectRun());
            Lbl(page, "实时修改项目", Pad, 108, w, 22, Theme.SmallFont);
            _field = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Font = Theme.Font,
                Bounds = new Rectangle(Pad, 131, w, 32), IntegralHeight = false, DropDownHeight = 300 };
            _field.Items.AddRange(ForgeRun.Fields);
            page.Controls.Add(_field);
            _currentLabel = Lbl(page, "当前值　—", Pad, 173, w, 38, Theme.TitleFont, Theme.Text);
            _amount = new NumericUpDown { Minimum = 0, Maximum = 1000000000, Font = Theme.TitleFont,
                Bounds = new Rectangle(Pad, 236, w, 34), ThousandsSeparator = false };
            Lbl(page, "设为", Pad, 213, w, 20, Theme.SmallFont);
            page.Controls.Add(_amount);
            _apply = Btn(page, "应用到当前局", Pad, 282, 144, true, (_, _) => ChangeRun(false));
            _add = Btn(page, "增加", Pad + 154, 282, 136, false, (_, _) => ChangeRun(true));
            _actionStatus = Lbl(page, "", Pad, 327, w, 52, Theme.Font);
            Lbl(page, "窗口或无边框模式下可在游戏画面上操作。改完按面板热键返回游戏。", Pad, 402, w, 58, Theme.SmallFont);
            _field.SelectedIndexChanged += (_, _) => SelectRunField();
            _field.SelectedIndex = 0;
        }

        private void SelectRunField()
        {
            var f = Selected;
            _amount.Minimum = f.Minimum;
            _amount.DecimalPlaces = f.Decimal ? 2 : 0;
            _amount.Value = Math.Max(f.Minimum, f.Step);
            _add.Text = "+" + f.Step.ToString("N0");
            _add.Invalidate();
            _actionStatus.Text = "";
            RefreshRun();
            if (_run == null) return;
            try { _amount.Value = (decimal)Math.Clamp(_run.Read(f), f.Minimum, (double)_amount.Maximum); }
            catch (Exception ex) { _actionStatus.Text = ex.Message; }
        }

        private async Task ConnectRun()
        {
            if (_connecting) return;
            _autoAttach = true;
            if (!_live.Attach()) { _runStatus.Text = _live.LastError; return; }
            RefreshLive();
            var session = _live.Pm;
            _run = null;
            _connecting = true;
            _runStatus.Text = "正在识别当前锻造间…";
            _actionStatus.Text = "";
            RefreshRun();
            try
            {
                var result = await Task.Run(() =>
                {
                    using var reader = ProcessMemory.Open(session.Pid, false);
                    return ForgeRun.Connect(reader).ForSession(session);
                });
                if (IsDisposed || _live.Pm != session) return;
                if (!result.Current) throw new IOException("游戏场景已切换，请重新连接本局。");
                _run = result;
                _runStatus.Text = "已连接锻造间  ·  实时修改已就绪";
                SelectRunField();
            }
            catch (Exception ex) { if (!IsDisposed && _live.Pm == session) _runStatus.Text = ex.Message; }
            finally { _connecting = false; if (!IsDisposed) RefreshRun(); }
        }

        private void ChangeRun(bool add)
        {
            if (_run == null) return;
            try
            {
                var f = Selected;
                double value = add ? _run.Read(f) + f.Step : (double)_amount.Value;
                double actual = _run.Set(f, value);
                _actionStatus.ForeColor = Theme.Ok;
                _actionStatus.Text = f.Label + "已写入，读回 " + actual.ToString("G15", CultureInfo.InvariantCulture);
            }
            catch (Exception ex) { _actionStatus.ForeColor = Theme.Bad; _actionStatus.Text = ex.Message; }
            RefreshRun();
        }

        private void OnGameAttached()
        {
            if (_live.Pm == null) return;
            if (_run == null && !_connecting && _runStatus != null)
            {
                _runStatus.Text = "已检测到游戏进程 (PID " + _live.Pm.Pid + ")，进入锻造间后点“连接本局”。";
                _runStatus.ForeColor = Theme.Ok;
            }
            if (_tsAddrLabel != null && _live.TimeScaleAddr == 0 && _tsAddrLabel.Text.Contains("未找到"))
                _tsAddrLabel.Text = "timeScale 地址：未定位（点击“定位游戏速度”）";
            if (_scanStatus != null && (_scanStatus.Text.Contains("未附加") || _scanStatus.Text.Contains("未找到")))
                _scanStatus.Text = "已附加游戏进程 (PID " + _live.Pm.Pid + ")";
        }

        private void RefreshRun()
        {
            if (_field == null || Selected == null) return;
            if (_run != null && !_run.Current)
            {
                _run = null;
                _runStatus.Text = "锻造间已切换，请重新连接本局。";
            }
            _currentLabel.Text = "当前值　—";
            if (_run != null)
            {
                try { _currentLabel.Text = "当前值　" + _run.Read(Selected).ToString("G15", CultureInfo.InvariantCulture); }
                catch (Exception ex) { _run = null; _runStatus.Text = ex.Message; }
            }
            _connect.Enabled = !_connecting;
            _add.Enabled = _apply.Enabled = _run != null;
            _runStatus.ForeColor = _run != null || (_live.Attached && _runStatus.Text.StartsWith("已检测到游戏进程"))
                ? Theme.Ok
                : Theme.Warn;
        }

        private void Disconnect()
        {
            _live.Detach();
            _run = null;
            _gameWindow = IntPtr.Zero;
            _scanResults.Clear();
            _scanList.Items.Clear();
            _tsFreeze.Checked = false;
            _tsSlider.Enabled = _tsFreeze.Enabled = false;
            _tsSlider.Value = 1.0;
            _tsSlider.Invalidate();
            _tsFreeze.Invalidate();
            _tsAddrLabel.Text = "尚未定位速度";
            _runStatus.Text = "已断开，进入锻造间后可重新连接。";
            _actionStatus.Text = "";
            RefreshRun();
            RefreshLive();
        }
    }
}
