using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PhoneTool
{
    // ───────────────────────── ADB 실행 ─────────────────────────
    public class Adb
    {
        public string Exe;
        public string Serial;

        public string Run(string args, int timeoutMs = 20000)
        {
            var psi = new ProcessStartInfo(Exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            var sb = new StringBuilder();
            using (var p = new Process())
            {
                var outDone = new ManualResetEvent(false);
                var errDone = new ManualResetEvent(false);
                p.StartInfo = psi;
                p.OutputDataReceived += (s, e) => { if (e.Data == null) outDone.Set(); else lock (sb) sb.AppendLine(e.Data); };
                p.ErrorDataReceived += (s, e) => { if (e.Data == null) errDone.Set(); else lock (sb) sb.AppendLine(e.Data); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    throw new Exception("adb 응답 시간 초과: " + args);
                }
                // adb 서버가 처음 뜰 때 파이프를 물고 있을 수 있어 무한정 기다리지 않는다.
                outDone.WaitOne(1000);
                errDone.WaitOne(200);
                string text;
                lock (sb) text = sb.ToString().Trim();
                if (p.ExitCode != 0) throw new Exception(text.Length > 0 ? text : "adb 오류 코드 " + p.ExitCode);
                return text;
            }
        }

        public string Shell(string cmd) { return Run("-s " + Serial + " shell " + cmd); }
    }

    public class DeviceInfo
    {
        public string State = "none";   // noadb, none, unauthorized, offline, multiple, ready
        public string Serial = "", Maker = "", Model = "", Android = "", OneUi = "";
        public bool IsSamsung { get { return Maker.Equals("samsung", StringComparison.OrdinalIgnoreCase); } }

        public static DeviceInfo Detect(Adb adb)
        {
            var d = new DeviceInfo();
            if (adb.Exe == null) { d.State = "noadb"; return d; }
            var found = adb.Run("devices", 30000).Split('\n')
                .Select(l => l.Trim().Split(new[] { '\t' }, StringSplitOptions.RemoveEmptyEntries))
                .Where(a => a.Length == 2).ToList();
            if (found.Count == 0) return d;
            if (found.Count > 1) { d.State = "multiple"; return d; }
            d.Serial = found[0][0];
            d.State = found[0][1] == "device" ? "ready" : found[0][1] == "unauthorized" ? "unauthorized" : "offline";
            if (d.State != "ready") return d;
            adb.Serial = d.Serial;
            d.Maker = adb.Shell("getprop ro.product.manufacturer");
            d.Model = adb.Shell("getprop ro.product.model");
            d.Android = adb.Shell("getprop ro.build.version.release");
            int v;
            if (int.TryParse(adb.Shell("getprop ro.build.version.oneui"), out v) && v > 0)
                d.OneUi = (v / 10000) + "." + (v / 100 % 100);
            return d;
        }
    }

    // ───────────────────────── 원래 값 백업 ─────────────────────────
    public class Backup
    {
        readonly string path;
        readonly Dictionary<string, string> map = new Dictionary<string, string>();

        public Backup(string dir, string serial)
        {
            var safe = new string(serial.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
            Directory.CreateDirectory(dir);
            path = Path.Combine(dir, safe + ".txt");
            if (!File.Exists(path)) return;
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                var i = line.IndexOf('\t');
                if (i > 0) map[line.Substring(0, i)] = line.Substring(i + 1);
            }
        }

        public bool Has(string key) { return map.ContainsKey(key); }
        public string Get(string key) { string v; return map.TryGetValue(key, out v) ? v : null; }
        // 처음 바꾸기 전 값만 기억한다.
        public void Remember(string key, string value) { if (!map.ContainsKey(key)) { map[key] = value; Save(); } }
        public void Forget(string key) { if (map.Remove(key)) Save(); }
        void Save() { File.WriteAllLines(path, map.Select(kv => kv.Key + "\t" + kv.Value).ToArray(), Encoding.UTF8); }
    }

    // ───────────────────────── 설정 항목 ─────────────────────────
    public abstract class Tweak
    {
        public string Id, Title, Desc;
        public bool SamsungOnly;
        public virtual bool Available(Adb adb, DeviceInfo d) { return !SamsungOnly || d.IsSamsung; }
        public abstract bool IsApplied(Adb adb);
        public abstract void Apply(Adb adb, Backup b);
        public abstract void Restore(Adb adb, Backup b);
        public abstract bool HasBackup(Backup b);
    }

    public class Setting
    {
        public string Ns, Key, Value, Default; // Default == "null" 이면 키 삭제
        public Setting(string ns, string key, string value, string def) { Ns = ns; Key = key; Value = value; Default = def; }
        public string Name { get { return Ns + "/" + Key; } }

        public string Read(Adb adb) { return adb.Shell("settings get " + Ns + " " + Key); }

        public void Write(Adb adb, string v)
        {
            if (v == "null") adb.Shell("settings delete " + Ns + " " + Key);
            else adb.Shell("settings put " + Ns + " " + Key + " " + v);
            var now = Read(adb);
            if (now != v) throw new Exception("폰이 값을 받아들이지 않았습니다 (" + Key + " = " + now + ")");
        }
    }

    public class SettingsTweak : Tweak
    {
        public Setting[] Settings;
        public string After; // 적용 후 실행할 셸 명령

        public override bool IsApplied(Adb adb) { return Settings.All(s => s.Read(adb) == s.Value); }
        public override bool HasBackup(Backup b) { return Settings.Any(s => b.Has(s.Name)); }

        public override void Apply(Adb adb, Backup b)
        {
            foreach (var s in Settings)
            {
                var old = s.Read(adb);
                if (old == s.Value) continue;
                b.Remember(s.Name, old);
                s.Write(adb, s.Value);
            }
            RunAfter(adb);
        }

        public override void Restore(Adb adb, Backup b)
        {
            var recorded = HasBackup(b); // 기록이 있으면 실제로 바꿨던 값만 되돌린다
            foreach (var s in Settings)
            {
                if (recorded && !b.Has(s.Name)) continue;
                s.Write(adb, b.Get(s.Name) ?? s.Default);
                b.Forget(s.Name);
            }
            RunAfter(adb);
        }

        void RunAfter(Adb adb)
        {
            if (After == null) return;
            try { adb.Shell(After); } catch { } // 카메라 앱 재시작 실패는 무시
        }
    }

    public class DensityTweak : Tweak
    {
        static int Parse(string text, string label)
        {
            foreach (var line in text.Split('\n'))
            {
                int v;
                if (line.Trim().StartsWith(label) && int.TryParse(line.Substring(line.IndexOf(':') + 1).Trim(), out v)) return v;
            }
            return 0;
        }

        static int Target(string wm)
        {
            var phys = Parse(wm, "Physical density");
            if (phys == 0) throw new Exception("화면 밀도를 읽지 못했습니다: " + wm);
            return (int)Math.Round(phys * 0.9);
        }

        public override bool IsApplied(Adb adb)
        {
            var wm = adb.Shell("wm density");
            return Parse(wm, "Override density") == Target(wm);
        }

        public override bool HasBackup(Backup b) { return b.Has("density"); }

        public override void Apply(Adb adb, Backup b)
        {
            var wm = adb.Shell("wm density");
            var cur = Parse(wm, "Override density");
            var target = Target(wm);
            if (cur == target) return;
            b.Remember("density", cur == 0 ? "reset" : cur.ToString());
            adb.Shell("wm density " + target);
        }

        public override void Restore(Adb adb, Backup b)
        {
            adb.Shell("wm density " + (b.Get("density") ?? "reset"));
            b.Forget("density");
        }
    }

    public class PackageTweak : Tweak
    {
        public string Package;

        static bool Listed(string output, string pkg) { return output.Split('\n').Any(l => l.Trim() == "package:" + pkg); }

        public override bool Available(Adb adb, DeviceInfo d) { return Listed(adb.Shell("pm list packages " + Package), Package); }
        public override bool IsApplied(Adb adb) { return Listed(adb.Shell("pm list packages -d " + Package), Package); }
        public override bool HasBackup(Backup b) { return b.Has("pkg/" + Package); }

        public override void Apply(Adb adb, Backup b)
        {
            if (IsApplied(adb)) return;
            b.Remember("pkg/" + Package, "enabled");
            adb.Shell("pm disable-user --user 0 " + Package); // 삭제가 아니라 '사용 중지'
            if (!IsApplied(adb)) { b.Forget("pkg/" + Package); throw new Exception("이 폰에서는 끌 수 없는 앱입니다."); }
        }

        public override void Restore(Adb adb, Backup b)
        {
            adb.Shell("pm enable " + Package);
            b.Forget("pkg/" + Package);
        }
    }

    public static class Catalog
    {
        public static List<Tweak> Settings()
        {
            return new List<Tweak>
            {
                new SettingsTweak { Id = "shutter", SamsungOnly = true, Title = "카메라 셔터음 끄기",
                    Desc = "폰을 무음·진동으로 두면 소리가 안 납니다. 업데이트 후엔 다시 적용하세요.",
                    Settings = new[] { new Setting("system", "csc_pref_camera_forced_shuttersound_key", "0", "1") },
                    After = "am force-stop com.sec.android.app.camera" },
                new SettingsTweak { Id = "anim", Title = "화면 전환 2배 빠르게",
                    Desc = "애니메이션 배율 3개를 0.5배로 바꿉니다. 체감 속도가 빨라집니다.",
                    Settings = new[] {
                        new Setting("global", "window_animation_scale", "0.5", "1.0"),
                        new Setting("global", "transition_animation_scale", "0.5", "1.0"),
                        new Setting("global", "animator_duration_scale", "0.5", "1.0") } },
                new SettingsTweak { Id = "hz", Title = "120Hz 항상 고정",
                    Desc = "120Hz 지원 기기 전용. 부드러워지지만 배터리를 더 씁니다.",
                    Settings = new[] { new Setting("system", "min_refresh_rate", "120.0", "null") } },
                new SettingsTweak { Id = "dns", Title = "광고 차단 DNS (AdGuard)",
                    Desc = "앱·웹 광고 일부를 막습니다. 접속 주소 조회(DNS)가 AdGuard 서버를 거칩니다.",
                    Settings = new[] {
                        new Setting("global", "private_dns_specifier", "dns.adguard-dns.com", "null"),
                        new Setting("global", "private_dns_mode", "hostname", "opportunistic") } },
                new SettingsTweak { Id = "awake", Title = "충전 중에는 화면 안 끄기",
                    Desc = "충전기를 꽂아 둔 동안 화면이 계속 켜집니다.",
                    Settings = new[] { new Setting("global", "stay_on_while_plugged_in", "7", "0") } },
                new SettingsTweak { Id = "timeout", Title = "화면 자동 꺼짐 30분",
                    Desc = "설정 메뉴의 최대값보다 길게 늘립니다.",
                    Settings = new[] { new Setting("system", "screen_off_timeout", "1800000", "30000") } },
                new DensityTweak { Id = "density", Title = "화면에 더 많이 보이게",
                    Desc = "화면 밀도(DPI)를 기본값보다 10% 낮춰 글자와 아이콘이 작아집니다." },
            };
        }

        public static List<Tweak> Apps()
        {
            Func<string, string, string, Tweak> app = (pkg, title, desc) =>
                new PackageTweak { Id = pkg, Package = pkg, Title = title, Desc = desc };
            return new List<Tweak>
            {
                app("com.facebook.appmanager", "Facebook 앱 관리자", "기본 탑재된 백그라운드 서비스"),
                app("com.facebook.services", "Facebook 서비스", "기본 탑재된 백그라운드 서비스"),
                app("com.facebook.system", "Facebook 시스템", "기본 탑재된 백그라운드 서비스"),
                app("com.netflix.partner.activation", "Netflix 파트너 활성화", "기본 탑재 서비스 (Netflix 앱과 별개)"),
                app("com.samsung.android.bixby.agent", "빅스비 음성", "빅스비를 안 쓰는 경우"),
                app("com.samsung.android.app.spage", "Samsung Free / 뉴스 화면", "홈 화면 왼쪽 페이지"),
                app("com.samsung.android.arzone", "AR Zone", "AR 이모지·AR 낙서"),
                app("com.microsoft.skydrive", "OneDrive", "갤러리의 OneDrive 동기화를 쓴다면 끄지 마세요"),
            };
        }
    }

    // ───────────────────────── 화면 ─────────────────────────
    public class Row : Panel
    {
        public Tweak Tweak;
        public Label State = new Label();
        public Button ApplyBtn = new Button(), RestoreBtn = new Button();
        public bool Applied;

        public Row(Tweak t)
        {
            Tweak = t;
            Size = new Size(674, 62);
            Margin = new Padding(6, 3, 0, 3);
            BackColor = Color.White;

            var title = new Label { Text = t.Title, Location = new Point(10, 8), AutoSize = true,
                Font = new Font("Malgun Gothic", 10f, FontStyle.Bold) };
            var desc = new Label { Text = t.Desc, Location = new Point(10, 33), Size = new Size(452, 22),
                ForeColor = Color.DimGray, Font = new Font("Malgun Gothic", 8.25f), AutoEllipsis = true };
            State.Location = new Point(348, 9); State.Size = new Size(110, 20); State.TextAlign = ContentAlignment.MiddleRight;
            ApplyBtn.Text = t is PackageTweak ? "끄기" : "적용";
            ApplyBtn.Name = "apply_" + t.Id;
            ApplyBtn.Location = new Point(468, 15); ApplyBtn.Size = new Size(94, 32);
            RestoreBtn.Text = t is PackageTweak ? "다시 켜기" : "원래대로";
            RestoreBtn.Name = "restore_" + t.Id;
            RestoreBtn.Location = new Point(570, 15); RestoreBtn.Size = new Size(94, 32);
            var tip = new ToolTip();
            tip.SetToolTip(desc, t.Desc);
            Controls.AddRange(new Control[] { title, State, desc, ApplyBtn, RestoreBtn });
            State.BringToFront();
        }
    }

    public class MainForm : Form
    {
        readonly string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        readonly Adb adb = new Adb();
        readonly List<Row> rows = new List<Row>();
        readonly Label status = new Label(), detail = new Label(), noApps = new Label();
        readonly Button download = new Button(), restoreAll = new Button(), recheck = new Button();
        readonly TextBox log = new TextBox();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 2500 };
        DeviceInfo device = new DeviceInfo();
        string shownKey = "";
        public bool Busy;
        readonly bool adbWasRunning = Process.GetProcessesByName("adb").Length > 0;

        public MainForm()
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Malgun Gothic", 9f);
            Text = "폰 숨은 설정 원클릭";
            ClientSize = new Size(740, 680);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            status.Location = new Point(14, 10); status.Size = new Size(560, 28);
            status.Font = new Font("Malgun Gothic", 12f, FontStyle.Bold);
            detail.Location = new Point(15, 40); detail.Size = new Size(560, 38); detail.ForeColor = Color.DimGray;
            download.Text = "ADB 내려받기"; download.Name = "download";
            download.Location = new Point(590, 14); download.Size = new Size(136, 32); download.Visible = false;
            download.Click += async (s, e) => await DownloadAdb();
            recheck.Text = "새로고침"; recheck.Location = new Point(590, 50); recheck.Size = new Size(136, 28);
            recheck.Click += async (s, e) => { shownKey = ""; await Poll(); };

            var tabs = new TabControl { Location = new Point(10, 88), Size = new Size(720, 440), Name = "tabs" };
            tabs.TabPages.Add(ListPage("갤럭시 · 안드로이드", Catalog.Settings(), null));
            tabs.TabPages.Add(ListPage("안 쓰는 기본 앱 끄기", Catalog.Apps(), noApps));
            tabs.TabPages.Add(IPhonePage());

            restoreAll.Text = "이 프로그램으로 바꾼 것 전부 원래대로"; restoreAll.Name = "restoreAll";
            restoreAll.Location = new Point(10, 536); restoreAll.Size = new Size(300, 32);
            restoreAll.Click += async (s, e) => await RestoreAll();
            log.Location = new Point(10, 576); log.Size = new Size(720, 94);
            log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical; log.Name = "log";

            Controls.AddRange(new Control[] { status, detail, download, recheck, tabs, restoreAll, log });
            ResumeLayout(false);

            SetRowsEnabled(false);
            FindAdb();
            timer.Tick += async (s, e) => await Poll();
            Shown += async (s, e) => { timer.Start(); await Poll(); };
            FormClosed += (s, e) =>
            {
                timer.Stop();
                // 직접 내려받은 adb는 서버를 꺼서 폴더를 잠그지 않게 한다.
                if (!adbWasRunning && adb.Exe != null && adb.Exe.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
                    try { adb.Run("kill-server", 5000); } catch { }
            };
        }

        TabPage ListPage(string name, List<Tweak> tweaks, Label empty)
        {
            var page = new TabPage(name) { BackColor = Color.FromArgb(240, 242, 245) };
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
            if (empty != null)
            {
                empty.AutoSize = true; empty.Margin = new Padding(10); empty.Text = "폰을 연결하면 끌 수 있는 앱이 여기에 표시됩니다.";
                flow.Controls.Add(empty);
            }
            foreach (var t in tweaks)
            {
                var row = new Row(t);
                if (t is PackageTweak) row.Visible = false;
                row.ApplyBtn.Click += async (s, e) => await Act(row, true);
                row.RestoreBtn.Click += async (s, e) => await Act(row, false);
                rows.Add(row);
                flow.Controls.Add(row);
            }
            page.Controls.Add(flow);
            return page;
        }

        TabPage IPhonePage()
        {
            var page = new TabPage("아이폰") { BackColor = Color.White };
            var text = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
                BackColor = Color.White, ScrollBars = ScrollBars.Vertical, TabStop = false };
            text.Text = string.Join("\r\n", new[]
            {
                "아이폰은 원클릭 버튼을 만들 수 없습니다.",
                "",
                "아이폰의 '개발자 모드'는 앱 개발·테스트용이라 셔터음 같은 시스템 설정을 바꾸지 못합니다.",
                "국내판 아이폰 셔터음을 끄는 공식 방법은 없고, 비공식 도구는 보안 취약점을 이용해서",
                "iOS 업데이트로 막히거나 폰에 문제를 일으킬 수 있어 넣지 않았습니다.",
                "",
                "대신 소리 없이 찍는 방법",
                "  1. 카메라를 '비디오'로 바꾸고 녹화를 시작한 뒤, 옆에 생기는 흰색 버튼으로 사진 촬영",
                "     (녹화 시작·종료음은 날 수 있고, 화질은 일반 사진보다 낮습니다)",
                "  2. App Store의 무음 카메라 앱 사용",
            });
            text.Select(0, 0);
            page.Padding = new Padding(14);
            page.Controls.Add(text);
            return page;
        }

        void FindAdb()
        {
            var candidates = new List<string> { Path.Combine(baseDir, "platform-tools", "adb.exe") };
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                if (dir.Trim().Length > 0)
                    try { candidates.Add(Path.Combine(dir.Trim().Trim('"'), "adb.exe")); } catch { }
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "platform-tools", "adb.exe"));
            adb.Exe = candidates.FirstOrDefault(File.Exists);
        }

        void Log(string msg) { log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + msg + "\r\n"); }

        void SetRowsEnabled(bool on)
        {
            foreach (var r in rows) r.ApplyBtn.Enabled = r.RestoreBtn.Enabled = on;
            restoreAll.Enabled = on;
        }

        async Task Poll()
        {
            if (Busy) return;
            Busy = true;
            try
            {
                var d = await Task.Run(() => DeviceInfo.Detect(adb));
                var key = d.State + d.Serial;
                device = d;
                if (key == shownKey) return;
                shownKey = key;
                ShowStatus(d);
                SetRowsEnabled(false);
                if (d.State == "ready") await RefreshRows();
                else foreach (var r in rows) { r.State.Text = ""; if (r.Tweak is PackageTweak) r.Visible = false; }
                if (d.State != "ready") noApps.Visible = true;
            }
            catch (Exception ex)
            {
                status.Text = "연결 확인 실패";
                status.ForeColor = Color.Firebrick;
                detail.Text = ex.Message;
                shownKey = "";
                SetRowsEnabled(false);
            }
            finally { Busy = false; }
        }

        void ShowStatus(DeviceInfo d)
        {
            download.Visible = d.State == "noadb";
            status.ForeColor = d.State == "ready" ? Color.SeaGreen : Color.DarkOrange;
            switch (d.State)
            {
                case "noadb":
                    status.Text = "ADB가 없습니다";
                    detail.Text = "오른쪽 'ADB 내려받기'를 한 번만 누르세요. (구글 공식 platform-tools)"; break;
                case "none":
                    status.Text = "폰을 USB로 연결하세요";
                    detail.Text = "개발자 옵션에서 'USB 디버깅' 켜기. 갤럭시는 '보안 위험 자동 차단'도 꺼야 합니다.\n연결해도 안 보이면 삼성 USB 드라이버를 설치하세요."; break;
                case "unauthorized":
                    status.Text = "폰 화면에서 '허용'을 눌러 주세요";
                    detail.Text = "'USB 디버깅을 허용하시겠습니까?' 창이 떠 있습니다."; break;
                case "offline":
                    status.Text = "폰이 응답하지 않습니다";
                    detail.Text = "케이블을 뽑았다가 다시 연결하세요."; break;
                case "multiple":
                    status.Text = "폰이 여러 대 연결되어 있습니다";
                    detail.Text = "바꿀 폰 한 대만 남기고 분리하세요."; break;
                default:
                    status.Text = "연결됨: " + d.Model;
                    detail.Text = d.Maker + " · Android " + d.Android + (d.OneUi.Length > 0 ? " · One UI " + d.OneUi : ""); break;
            }
        }

        async Task RefreshRows()
        {
            var d = device;
            var list = rows.ToList();
            var results = await Task.Run(() => list.Select(r =>
            {
                try
                {
                    if (!r.Tweak.Available(adb, d)) return "unavailable";
                    return r.Tweak.IsApplied(adb) ? "on" : "off";
                }
                catch { return "error"; }
            }).ToList());

            var anyApp = false;
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                var s = results[i];
                var isApp = r.Tweak is PackageTweak;
                if (isApp) { r.Visible = s != "unavailable"; anyApp |= s != "unavailable"; }
                r.ApplyBtn.Enabled = r.RestoreBtn.Enabled = s == "on" || s == "off";
                r.State.Text = s == "on" ? (isApp ? "● 꺼짐" : "● 적용됨") : s == "off" ? (isApp ? "○ 켜짐" : "○ 기본") :
                    s == "unavailable" ? "삼성 전용" : "확인 불가";
                r.State.ForeColor = s == "on" ? Color.SeaGreen : Color.Gray;
                r.Applied = s == "on";
            }
            noApps.Visible = !anyApp;
            noApps.Text = "이 폰에는 목록에 있는 앱이 없습니다.";
            restoreAll.Enabled = true;
        }

        Backup OpenBackup() { return new Backup(Path.Combine(baseDir, "backup"), device.Serial); }

        async Task Act(Row row, bool apply)
        {
            if (!apply && device.State == "ready" && !row.Tweak.HasBackup(OpenBackup()))
            {
                if (!row.Applied)
                {
                    Log(row.Tweak.Title + ": 이 프로그램이 바꾼 기록이 없어 그대로 두었습니다.");
                    return;
                }
                var ok = MessageBox.Show(this,
                    "이 설정은 이 프로그램이 바꾼 기록이 없습니다.\n(직접 또는 다른 도구로 바꾼 것일 수 있습니다)\n\n기본값으로 되돌릴까요?",
                    row.Tweak.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (ok != DialogResult.Yes) return;
            }
            await Work(() =>
            {
                var b = OpenBackup();
                if (apply) row.Tweak.Apply(adb, b); else row.Tweak.Restore(adb, b);
                return row.Tweak.Title + (apply ? " → 적용 완료" : " → 원래대로 완료");
            }, row.Tweak.Title);
        }

        async Task RestoreAll()
        {
            var list = rows.Select(r => r.Tweak).ToList();
            await Work(() =>
            {
                var b = OpenBackup();
                var done = 0;
                var failed = new List<string>();
                foreach (var t in list.Where(t => t.HasBackup(b)))
                    try { t.Restore(adb, b); done++; }
                    catch (Exception ex) { failed.Add(t.Title + ": " + ex.Message); }
                if (failed.Count > 0) throw new Exception(string.Join(" / ", failed));
                return done == 0 ? "되돌릴 항목이 없습니다." : done + "개 항목을 원래대로 돌렸습니다.";
            }, "전부 원래대로");
        }

        async Task Work(Func<string> job, string name)
        {
            // 진행 중인 연결 확인이 끝난 뒤 실행
            SetRowsEnabled(false);
            while (Busy) await Task.Delay(100);
            Busy = true;
            try
            {
                if (device.State != "ready") { Log("폰이 연결되어 있지 않습니다."); return; }
                try { Log(await Task.Run(job)); }
                catch (Exception ex) { Log(name + " 실패: " + ex.Message); }
                await RefreshRows();
            }
            catch (Exception ex) { Log(ex.Message); shownKey = ""; }
            finally { Busy = false; }
        }

        async Task DownloadAdb()
        {
            var ok = MessageBox.Show(this,
                "구글 서버(dl.google.com)에서 Android platform-tools를 내려받습니다.\n" +
                "내려받으면 Android SDK 라이선스 약관에 동의하는 것으로 간주됩니다.\n\n계속할까요?",
                "ADB 내려받기", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ok != DialogResult.Yes) return;
            download.Enabled = false;
            var zip = Path.Combine(baseDir, "platform-tools.zip");
            try
            {
                Log("ADB 내려받는 중...");
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
                using (var web = new WebClient())
                    await web.DownloadFileTaskAsync(new Uri("https://dl.google.com/android/repository/platform-tools-latest-windows.zip"), zip);
                await Task.Run(() => Extract(zip, baseDir));
                FindAdb();
                shownKey = "";
                Log("ADB 설치 완료");
            }
            catch (Exception ex) { Log("내려받기 실패: " + ex.Message); }
            finally
            {
                if (File.Exists(zip)) try { File.Delete(zip); } catch { }
                download.Enabled = true;
            }
            await Poll();
        }

        static void Extract(string zip, string dir)
        {
            var root = Path.GetFullPath(dir);
            using (var archive = ZipFile.OpenRead(zip))
                foreach (var entry in archive.Entries)
                {
                    var target = Path.GetFullPath(Path.Combine(root, entry.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry.Name.Length == 0) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, true);
                }
        }
    }

    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
