// SPDX-License-Identifier: GPL-3.0-or-later
// Installs Rhinder in Rhino 9 and Blender for the current user. No administrator rights needed.
// It only runs Rhino's own package installer (Yak.exe) and Blender's own extension installer.
// Run with /quiet to install everything without a window; the log goes to %TEMP%\RhinderSetup.log.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Rhinder Setup")]
[assembly: AssemblyProduct("Rhinder")]
[assembly: AssemblyCompany("Md Toki Tazwar")]
[assembly: AssemblyVersion("1.3.1.0")]
[assembly: AssemblyFileVersion("1.3.1.0")]

static class Setup
{
    public class Target { public string Name, Exe; public bool Rhino, On; }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("/quiet", StringComparison.OrdinalIgnoreCase)))
        {
            var log = new StringBuilder();
            bool ok = Install(Find().Where(t => t.On).ToList(), s => log.AppendLine(s));
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "RhinderSetup.log"), log.ToString());
            return ok ? 0 : 1;
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupForm());
        return 0;
    }

    // Rhino 9 and every Blender 4.2 or newer. Only the newest Blender is ticked.
    public static List<Target> Find()
    {
        var list = new List<Target>();
        string programs = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string rhino = null;
        using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var key = hklm.OpenSubKey(@"SOFTWARE\McNeel\Rhinoceros\9.0\Install"))
            if (key != null) rhino = key.GetValue("Path") as string;
        foreach (string dir in new[] { rhino, Path.Combine(programs, @"Rhino 9\System") })
        {
            if (string.IsNullOrEmpty(dir)) continue;
            string yak = Path.Combine(dir, "Yak.exe");
            if (!File.Exists(yak)) continue;
            list.Add(new Target { Name = "Rhino 9", Exe = yak, Rhino = true, On = true });
            break;
        }
        string home = Path.Combine(programs, "Blender Foundation");
        var found = new List<KeyValuePair<Version, string>>();
        if (Directory.Exists(home))
            foreach (string dir in Directory.GetDirectories(home, "Blender *"))
            {
                Version v;
                string exe = Path.Combine(dir, "blender.exe");
                if (File.Exists(exe) && Version.TryParse(Path.GetFileName(dir).Substring(8), out v) && v >= new Version(4, 2))
                    found.Add(new KeyValuePair<Version, string>(v, exe));
            }
        bool first = true;
        foreach (var b in found.OrderByDescending(b => b.Key))
        {
            list.Add(new Target { Name = "Blender " + b.Key, Exe = b.Value, On = first });
            first = false;
        }
        return list;
    }

    public static string Open()
    {
        bool rhino = Process.GetProcessesByName("Rhino").Length > 0, blender = Process.GetProcessesByName("blender").Length > 0;
        return rhino && blender ? "Rhino and Blender" : rhino ? "Rhino" : blender ? "Blender" : null;
    }

    public static bool Install(List<Target> targets, Action<string> say)
    {
        if (targets.Count == 0) { say("Rhino 9 and Blender 4.2 or newer were not found."); return false; }
        string open = Open();
        if (open != null) { say("Please close " + open + " first, then try again."); return false; }
        string temp = Path.Combine(Path.GetTempPath(), "RhinderSetup-" + Guid.NewGuid().ToString("N"));
        bool all = true;
        try
        {
            Directory.CreateDirectory(temp);
            string yak = Unpack(".yak", temp), zip = Unpack(".zip", temp);
            foreach (var t in targets)
            {
                say("Installing in " + t.Name + "...");
                string output;
                bool ok;
                if (t.Rhino)
                {
                    Run(t.Exe, "uninstall rhinder", out output);    // an older copy, if there is one
                    ok = Run(t.Exe, "install rhinder --source \"" + temp + "\"", out output) == 0
                         && output.IndexOf("Successfully installed", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                else
                    ok = Run(t.Exe, "--command extension install-file -r user_default -e \"" + zip + "\"", out output) == 0
                         && output.IndexOf("nstalled \"rhinder\"", StringComparison.Ordinal) >= 0;
                say(ok ? t.Name + ": done" : t.Name + ": did not install.\r\n" + output.Trim());
                all &= ok;
            }
        }
        catch (Exception e) { say("Setup stopped: " + e.Message); all = false; }
        finally { try { Directory.Delete(temp, true); } catch (Exception) { } }
        return all;
    }

    static string Unpack(string ending, string folder)
    {
        var a = Assembly.GetExecutingAssembly();
        string name = a.GetManifestResourceNames().First(n => n.EndsWith(ending)), path = Path.Combine(folder, name);
        using (var from = a.GetManifestResourceStream(name))
        using (var to = File.Create(path)) from.CopyTo(to);
        return path;
    }

    static int Run(string exe, string arguments, out string output)
    {
        var text = new StringBuilder();
        var info = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath()
        };
        using (var p = new Process { StartInfo = info })
        {
            DataReceivedEventHandler add = (s, e) => { if (e.Data != null) lock (text) text.AppendLine(e.Data); };
            p.OutputDataReceived += add;
            p.ErrorDataReceived += add;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(180000))
            {
                try { p.Kill(); } catch (Exception) { }
                output = "It took too long and was stopped.";
                return -1;
            }
            p.WaitForExit();
            lock (text) output = text.ToString();
            return p.ExitCode;
        }
    }
}

class SetupForm : Form
{
    readonly List<CheckBox> boxes = new List<CheckBox>();
    readonly Button go = new Button { Text = "Install", Width = 130, Height = 36 };
    readonly TextBox log = new TextBox { Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Color.White, TabStop = false };
    bool finished;

    public SetupForm()
    {
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.5f);
        Text = "Rhinder 1.3.1 Setup";
        BackColor = Color.White;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

        var picture = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(24, 22, 84, 84) };
        picture.Image = Image.FromStream(Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png"));
        var title = new Label { Text = "Rhinder", Font = new Font("Segoe UI", 22, FontStyle.Bold), ForeColor = Color.FromArgb(28, 35, 64), AutoSize = true, Location = new Point(120, 26) };
        var about = new Label { Text = "Live link from Rhino to Blender (beta)", ForeColor = Color.FromArgb(90, 96, 114), AutoSize = true, Location = new Point(124, 72) };
        Controls.AddRange(new Control[] { picture, title, about });

        int y = 128;
        Controls.Add(new Label { Text = "Install in:", AutoSize = true, Location = new Point(24, y) });
        y += 26;
        var targets = Setup.Find();
        foreach (var t in targets)
        {
            var box = new CheckBox { Text = t.Name, Checked = t.On, Tag = t, AutoSize = true, Location = new Point(28, y) };
            boxes.Add(box);
            Controls.Add(box);
            y += 27;
        }
        var missing = new List<string>();
        if (!targets.Any(t => t.Rhino)) missing.Add("Rhino 9 was not found on this computer.");
        if (!targets.Any(t => !t.Rhino)) missing.Add("Blender 4.2 or newer was not found in its usual folder.");
        foreach (string m in missing)
        {
            Controls.Add(new Label { Text = m, ForeColor = Color.FromArgb(176, 42, 55), AutoSize = true, Location = new Point(28, y) });
            y += 25;
        }
        y += 8;
        log.Bounds = new Rectangle(28, y, 404, 88);
        log.Text = "Close Rhino and Blender, then click Install.";
        Controls.Add(log);
        y += 100;
        go.Location = new Point(302, y);
        go.Enabled = targets.Count > 0;
        go.Click += (s, e) => { if (finished) Close(); else Start(); };
        AcceptButton = go;
        Controls.Add(go);
        var link = new LinkLabel { Text = "Guide and source code", AutoSize = true, Location = new Point(25, y + 9) };
        link.LinkClicked += (s, e) => Process.Start(new ProcessStartInfo("https://github.com/tokiarch/rhinder") { UseShellExecute = true });
        Controls.Add(link);
        ClientSize = new Size(456, y + 56);
    }

    void Start()
    {
        var picked = boxes.Where(b => b.Checked).Select(b => (Setup.Target)b.Tag).ToList();
        if (picked.Count == 0) { log.Text = "Tick at least one program."; return; }
        go.Enabled = false;
        foreach (var b in boxes) b.Enabled = false;
        log.Text = "";
        Action<string> say = s => BeginInvoke((Action)(() => log.AppendText((log.TextLength > 0 ? "\r\n" : "") + s)));
        var work = new Thread(() =>
        {
            bool ok = Setup.Install(picked, say);
            BeginInvoke((Action)(() =>
            {
                go.Enabled = true;
                if (ok)
                {
                    finished = true;
                    go.Text = "Finish";
                    log.AppendText("\r\nReady. In Rhino, type RhinderPanel and click Open Blender.");
                }
                else { log.ScrollBars = ScrollBars.Vertical; foreach (var b in boxes) b.Enabled = true; }
            }));
        }) { IsBackground = true };
        work.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!go.Enabled && boxes.Any(b => !b.Enabled)) e.Cancel = true;    // still installing
        base.OnFormClosing(e);
    }
}
