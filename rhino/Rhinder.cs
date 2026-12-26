// SPDX-License-Identifier: GPL-3.0-or-later
// Rhinder for Rhino 9: sends the open model to Blender while you work.
// One way (Rhino -> Blender). Listens on this computer only (127.0.0.1).
// It never edits the Rhino document.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Rhino;
using Rhino.Commands;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.PlugIns;

[assembly: AssemblyTitle("Rhinder")]
[assembly: AssemblyVersion("1.3.1.0")]
[assembly: AssemblyFileVersion("1.3.1.0")]
[assembly: AssemblyInformationalVersion("1.3.1")]
[assembly: Guid("b6285110-6188-46b4-b1bb-edfe13b9b047")]
[assembly: PlugInDescription(DescriptionType.Organization, "Md Toki Tazwar")]
[assembly: PlugInDescription(DescriptionType.WebSite, "https://github.com/tokiarch/rhinder")]

[assembly: PlugInDescription(DescriptionType.Icon, "Rhinder.icon.ico")]

namespace Rhinder
{
    public class RhinderPlugIn : PlugIn
    {
        public static RhinderPlugIn Instance { get; private set; }
        public RhinderPlugIn() { Instance = this; }
        // Loaded at startup, so the panel is always in the Panels menu.
        public override PlugInLoadTime LoadTime { get { return PlugInLoadTime.AtStartup; } }
        protected override LoadReturnCode OnLoad(ref string errorMessage)
        {
            Rhino.UI.Panels.RegisterPanel(this, typeof(RhinderPanel), "Rhinder", typeof(RhinderPlugIn).Assembly,
                                          "Rhinder.icon.ico", Rhino.UI.PanelType.System);
            return LoadReturnCode.Success;
        }
        protected override void OnShutdown() { Link.Stop(); base.OnShutdown(); }
    }

    [Guid("c0265646-e674-41e4-a7d9-174dbfd86aa6")]
    public class RhinderCommand : Command
    {
        public override string EnglishName { get { return "Rhinder"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            if (Link.Running)
            {
                Link.Stop();
                RhinoApp.WriteLine("Rhinder is off.");
                return Result.Success;
            }
            string error = Link.Start();
            if (error != null)
            {
                RhinoApp.WriteLine("Rhinder could not start: " + error);
                return Result.Failure;
            }
            RhinderPanel.Open();
            RhinoApp.WriteLine("Rhinder is on" + (Link.Live ? "" : " in Manual mode") + ". In Blender, press N in the 3D view, open the Rhinder tab and click Connect.");
            return Result.Success;
        }
    }

    [Guid("aec29a21-e5da-4d3a-8cb8-6706cdeabb4f")]
    public class RhinderModeCommand : Command
    {
        public override string EnglishName { get { return "RhinderMode"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            Link.Live = !Link.Live;
            RhinoApp.WriteLine(Link.Live ? "Rhinder: Live. Blender follows every change."
                                         : "Rhinder: Manual. Type RhinderUpdate to send your changes.");
            return Result.Success;
        }
    }

    [Guid("683cb5da-bb6c-4d9e-94a8-598067ec87a0")]
    public class RhinderUpdateCommand : Command
    {
        public override string EnglishName { get { return "RhinderUpdate"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            if (!Link.Connected) { RhinoApp.WriteLine("Blender is not connected."); return Result.Nothing; }
            Link.Update();
            RhinoApp.WriteLine(Link.Live ? "Rhinder is Live, so Blender is already up to date." : "Updating Blender.");
            return Result.Success;
        }
    }

    [Guid("818717f0-4172-47e2-b92d-40f8c3d1fc0c")]
    public class RhinderStatusCommand : Command
    {
        public override string EnglishName { get { return "RhinderStatus"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            RhinoApp.WriteLine(Link.Status());
            return Result.Success;
        }
    }

    [Guid("0926b99e-4b59-45ec-aaf6-41104b133682")]
    public class RhinderSkipCommand : Command
    {
        public override string EnglishName { get { return "RhinderSkip"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var now = new List<int>();
            foreach (var l in doc.Layers) if (!l.IsDeleted && Link.Skip.Contains(l.Id)) now.Add(l.Index);
            int[] picked;
            if (!Rhino.UI.Dialogs.ShowSelectMultipleLayersDialog(now, "Layers to leave out of Blender", false, out picked))
                return Result.Cancel;
            foreach (var l in doc.Layers) Link.Skip.Remove(l.Id);
            foreach (int i in picked) Link.Skip.Add(doc.Layers[i].Id);
            Link.SkipChanged();
            RhinoApp.WriteLine("Rhinder leaves out " + picked.Length + " layers and their sublayers.");
            return Result.Success;
        }
    }

    [Guid("7b29365d-b832-4552-941a-9f8ff486174a")]
    public class RhinderPanelCommand : Command
    {
        public override string EnglishName { get { return "RhinderPanel"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            RhinderPanel.Open();
            return Result.Success;
        }
    }

    [Guid("ff5fa106-7703-486b-9046-8b6666215576")]
    public class RhinderOpenBlenderCommand : Command
    {
        public override string EnglishName { get { return "RhinderOpenBlender"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            bool ok;
            RhinoApp.WriteLine(Blender.Open(out ok));
            return ok ? Result.Success : Result.Nothing;
        }
    }

    // ---- starting Blender --------------------------------------------------------

    static class Blender
    {
        static Process started;

        // Runs inside the new Blender once its window is up.
        const string Script =
            "import bpy\n" +
            "def rhinder_go():\n" +
            "    wm = bpy.context.window_manager\n" +
            "    if not wm.windows: return 0.5\n" +
            "    if hasattr(bpy.types, 'RHINDER_OT_connect'):\n" +
            "        bpy.ops.rhinder.connect()\n" +
            "        for area in wm.windows[0].screen.areas:\n" +
            "            if area.type == 'VIEW_3D': area.spaces.active.show_region_ui = True\n" +
            "        bpy.app.timers.register(rhinder_tab, first_interval=0.5)\n" +
            "    else:\n" +
            "        def draw(self, context):\n" +
            "            self.layout.label(text='Install the Rhinder add-on: Edit > Preferences > Get Extensions > Install from Disk')\n" +
            "        with bpy.context.temp_override(window=wm.windows[0]):\n" +
            "            wm.popup_menu(draw, title='Rhinder is not installed in this Blender', icon='INFO')\n" +
            "def rhinder_tab():\n" +
            "    for area in bpy.context.window_manager.windows[0].screen.areas:\n" +
            "        for region in area.regions:\n" +
            "            if area.type == 'VIEW_3D' and region.type == 'UI':\n" +
            "                try: region.active_panel_category = 'Rhinder'\n" +
            "                except Exception: pass\n" +
            "                region.tag_redraw()\n" +
            "bpy.app.timers.register(rhinder_go, first_interval=0.5)\n";

        // Turns the link on and starts Blender, unless one is already open. Returns what to tell the user.
        public static string Open(out bool ok)
        {
            ok = false;
            string error = Link.Running ? null : Link.Start();
            if (error != null) return "Could not start: " + error;
            if (Link.Connected) { ok = true; return "Blender is already connected."; }
            if (Starting()) { ok = true; return "Blender is starting. It connects by itself."; }
            if (IsOpen()) return "Blender is already open. There, press N, open the Rhinder tab and click Connect.";
            string exe = Find();
            if (exe == null) return "Blender was not found.";
            try
            {
                var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) };
                info.ArgumentList.Add("--python-expr");
                info.ArgumentList.Add(Script);
                started = Process.Start(info);
            }
            catch (Exception e) { return "Blender could not start: " + e.Message; }
            ok = true;
            return "Starting Blender. It connects by itself.";
        }

        static bool Starting()
        {
            try { return started != null && !started.HasExited && (DateTime.Now - started.StartTime).TotalSeconds < 30; }
            catch (Exception) { return false; }
        }

        static bool IsOpen()
        {
            try { if (started != null && !started.HasExited) return true; } catch (Exception) { }
            bool open = false;
            foreach (var p in Process.GetProcessesByName("blender"))
                using (p)
                    try { open |= p.MainWindowHandle != IntPtr.Zero; } catch (Exception) { }
            return open;
        }

        // The newest Blender that has Rhinder, else the newest one, else ask.
        static string Find()
        {
            var plugin = RhinderPlugIn.Instance;
            string best = plugin == null ? null : plugin.Settings.GetString("BlenderPath", null);
            if (!string.IsNullOrEmpty(best) && File.Exists(best)) return best;
            best = null;
            string home = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "Blender Foundation");
            string data = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "Blender Foundation", "Blender");
            Version bestVersion = null;
            bool bestHas = false;
            if (Directory.Exists(home))
                foreach (string dir in Directory.GetDirectories(home, "Blender *"))
                {
                    string exe = Path.Combine(dir, "blender.exe");
                    Version v;
                    if (!File.Exists(exe) || !Version.TryParse(Path.GetFileName(dir).Substring(8), out v)) continue;
                    if (v < new Version(4, 2)) continue;
                    bool has = false;
                    string ext = Path.Combine(data, v.ToString(2), "extensions");
                    try
                    {
                        if (Directory.Exists(ext))
                            foreach (string repo in Directory.GetDirectories(ext))
                                has |= File.Exists(Path.Combine(repo, "rhinder", "blender_manifest.toml"));
                    }
                    catch (Exception) { }
                    if (best != null && (bestHas && !has || bestHas == has && v < bestVersion)) continue;
                    best = exe; bestVersion = v; bestHas = has;
                }
            if (best != null) return best;
            var ask = new Rhino.UI.OpenFileDialog { Title = "Where is blender.exe?", Filter = "Blender (blender.exe)|blender.exe" };
            if (!ask.ShowOpenDialog()) return null;
            if (plugin != null) { plugin.Settings.SetString("BlenderPath", ask.FileName); plugin.SaveSettings(); }
            return ask.FileName;
        }
    }

    // ---- the panel in Rhino ------------------------------------------------------

    [Guid("02d9e64b-30e8-44dc-9f87-37ed52df96fe")]
    public class RhinderPanel : Eto.Forms.Panel
    {
        readonly Eto.Forms.Label status = new Eto.Forms.Label { Wrap = Eto.Forms.WrapMode.Word };
        readonly Eto.Forms.Button open = new Eto.Forms.Button { Text = "Open Blender" };
        readonly Eto.Forms.Button power = new Eto.Forms.Button();
        readonly Eto.Forms.Button update = new Eto.Forms.Button { Text = "Update Now" };
        readonly Eto.Forms.Button skip = new Eto.Forms.Button { Text = "Leave Out Layers..." };
        readonly Eto.Forms.RadioButtonList mode = new Eto.Forms.RadioButtonList { Spacing = new Eto.Drawing.Size(16, 0) };
        readonly Eto.Forms.UITimer timer = new Eto.Forms.UITimer { Interval = 0.5 };
        string note;
        bool filling;

        public RhinderPanel()
        {
            var logo = new Eto.Forms.ImageView
            {
                Image = Eto.Drawing.Bitmap.FromResource("Rhinder.icon.png", typeof(RhinderPanel).Assembly),
                Size = new Eto.Drawing.Size(64, 64)
            };
            var title = new Eto.Forms.Label { Text = "Rhinder", Font = Eto.Drawing.SystemFonts.Bold(16) };
            var about = new Eto.Forms.Label { Text = "Live link from Rhino to Blender", Wrap = Eto.Forms.WrapMode.Word };
            mode.Items.Add("Live"); mode.Items.Add("Manual");

            open.Click += (s, e) => { bool ok; note = Blender.Open(out ok); Fill(); };
            power.Click += (s, e) =>
            {
                note = null;
                if (Link.Running) Link.Stop();
                else { string error = Link.Start(); if (error != null) note = "Could not start: " + error; }
                Fill();
            };
            update.Click += (s, e) => { Link.Update(); Fill(); };
            skip.Click += (s, e) => RhinoApp.RunScript("_RhinderSkip", false);
            mode.SelectedIndexChanged += (s, e) => { if (!filling && mode.SelectedIndex >= 0) { Link.Live = mode.SelectedIndex == 0; Fill(); } };
            timer.Elapsed += (s, e) => Fill();
            Load += (s, e) => timer.Start();
            UnLoad += (s, e) => timer.Stop();

            var words = new Eto.Forms.StackLayout
            {
                Spacing = 2, HorizontalContentAlignment = Eto.Forms.HorizontalAlignment.Stretch,
                Items = { title, about }
            };
            var header = new Eto.Forms.StackLayout
            {
                Orientation = Eto.Forms.Orientation.Horizontal, Spacing = 10,
                VerticalContentAlignment = Eto.Forms.VerticalAlignment.Center,
                Items = { logo, new Eto.Forms.StackLayoutItem(words, true) }
            };
            var start = new Eto.Forms.TableLayout
            {
                Spacing = new Eto.Drawing.Size(6, 0),
                Rows = { new Eto.Forms.TableRow(new Eto.Forms.TableCell(open, true), new Eto.Forms.TableCell(power, true)) }
            };
            Content = new Eto.Forms.StackLayout
            {
                Padding = 10, Spacing = 8, HorizontalContentAlignment = Eto.Forms.HorizontalAlignment.Stretch,
                Items = { header, start, status, mode, update, skip }
            };
            Fill();
        }

        // The first time, as a tab beside Layers; after that, wherever the user put it.
        public static void Open()
        {
            Guid id = typeof(RhinderPanel).GUID;
            Guid[] bars = Rhino.UI.Panels.PanelDockBars(Rhino.UI.PanelIds.Layers);
            if (Rhino.UI.Panels.PanelDockBars(id).Length == 0 && bars.Length > 0) Rhino.UI.Panels.OpenPanel(bars[0], id, true);
            else Rhino.UI.Panels.OpenPanel(id, true);
        }

        static void Put(Eto.Forms.TextControl c, string text) { if (c.Text != text) c.Text = text; }

        static string Waiting(bool live)
        {
            int n = Link.WaitingNow;
            return live ? "" : n > 0 ? "\n" + n + (n == 1 ? " changed object" : " changed objects") + " waiting"
                 : Link.OtherWaiting ? "\nOther changes waiting" : "\nUp to date";
        }

        void Fill()
        {
            filling = true;
            bool on = Link.Running, connected = on && Link.Connected, live = Link.Live;
            Put(power, on ? "Turn Off" : "Turn On");
            if (connected) note = null;
            open.Enabled = !connected;
            Put(status, note != null ? note
                      : !on ? "Off"
                      : !connected ? "On. Click Open Blender, or in an open Blender press N, open the Rhinder tab and click Connect."
                      : "Connected: " + Link.ObjectCount() + " objects in Blender" + Waiting(live));
            if (mode.SelectedIndex != (live ? 0 : 1)) mode.SelectedIndex = live ? 0 : 1;
            update.Enabled = connected && !live;
            filling = false;
        }
    }

    // ---- one connected Blender -------------------------------------------------

    class Client
    {
        const long MaxQueued = 64L * 1024 * 1024;
        readonly TcpClient tcp;
        readonly NetworkStream stream;
        readonly BlockingCollection<byte[]> outbox = new BlockingCollection<byte[]>();
        long queued;
        public volatile bool Dead;
        // The latest list of what Blender already holds; set by the reader thread.
        public Dictionary<string, Dictionary<string, string[]>> Hello;
        // Short words from the buttons in Blender. A list sent before a word is always seen first.
        public readonly ConcurrentQueue<string> Words = new ConcurrentQueue<string>();
        public bool Camera = true;

        public Client(TcpClient t) { tcp = t; tcp.NoDelay = true; stream = t.GetStream(); }

        public bool Busy { get { return Interlocked.Read(ref queued) > MaxQueued; } }

        public void Run()
        {
            try
            {
                stream.ReadTimeout = 5000;
                var reader = new StreamReader(stream, new UTF8Encoding(false));
                if (reader.ReadLine() != "rhino-blender-link/1") { Close(); return; }
                stream.ReadTimeout = Timeout.Infinite;
                var w = new Thread(Write) { IsBackground = true, Name = "Rhinder writer" };
                w.Start();
                string line;
                while (!Dead && (line = reader.ReadLine()) != null)
                    if (line.StartsWith("!")) Words.Enqueue(line);
                    else Interlocked.Exchange(ref Hello,
                        JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string[]>>>(line));
            }
            catch (Exception) { }
            Close();
        }

        void Write()
        {
            try
            {
                while (!Dead)
                {
                    byte[] b;
                    if (outbox.TryTake(out b, 2000))
                    {
                        stream.Write(b, 0, b.Length);
                        Interlocked.Add(ref queued, -b.Length);
                    }
                    else
                    {
                        var ping = Pack(new Dictionary<string, object> { { "t", "ping" } }, null);
                        stream.Write(ping, 0, ping.Length);
                    }
                }
            }
            catch (Exception) { }
            Close();
        }

        static byte[] Pack(object header, byte[] body)
        {
            byte[] h = JsonSerializer.SerializeToUtf8Bytes(header);
            int n = body == null ? 0 : body.Length;
            var all = new byte[8 + h.Length + n];
            BitConverter.GetBytes(h.Length).CopyTo(all, 0);
            BitConverter.GetBytes(n).CopyTo(all, 4);
            h.CopyTo(all, 8);
            if (n > 0) Buffer.BlockCopy(body, 0, all, 8 + h.Length, n);
            return all;
        }

        public void Send(object header, byte[] body = null)
        {
            if (Dead) return;
            byte[] b = Pack(header, body);
            Interlocked.Add(ref queued, b.Length);
            outbox.Add(b);
        }

        public void Close()
        {
            Dead = true;
            try { tcp.Close(); } catch (Exception) { }
        }
    }

    // ---- geometry ready to send ------------------------------------------------

    class Piece { public Mesh Mesh; public string Mat; }

    class Built
    {
        public string Geo;
        public byte[] Body;
        public Dictionary<string, object> Header;
        public List<string> Mats = new List<string>();
    }

    class Sent { public string Geo, Head, Light; }

    static class Link
    {
        public const int Port = 47825;
        const int TickMs = 100, BudgetMs = 120;
        // Layers with more objects than this arrive in Blender as a few merged pieces.
        const int MergeOver = 1000, PerPiece = 2000;

        static TcpListener listener;
        static Timer timer;
        static volatile Client client;
        static int tickQueued;

        // Everything below is only touched on Rhino's main thread.
        static uint serial;
        static string docKey;
        static bool dirtyAll, checkLight, sentAny;
        static readonly HashSet<Guid> dirty = new HashSet<Guid>();
        static readonly Dictionary<Guid, Sent> sent = new Dictionary<Guid, Sent>();
        static readonly Dictionary<string, int> geoUse = new Dictionary<string, int>();
        static readonly Dictionary<string, string> sentMats = new Dictionary<string, string>();
        static readonly Dictionary<string, Built> defs = new Dictionary<string, Built>();
        // Merged layers: layer index -> number of pieces, and who is in which piece.
        static readonly Dictionary<int, int> merged = new Dictionary<int, int>();
        static readonly Dictionary<Guid, Guid> groupOf = new Dictionary<Guid, Guid>();
        static readonly Dictionary<Guid, HashSet<Guid>> members = new Dictionary<Guid, HashSet<Guid>>();
        static readonly Dictionary<Guid, int> memberLight = new Dictionary<Guid, int>();
        static readonly HashSet<Guid> dirtyGroups = new HashSet<Guid>();
        static readonly Stopwatch sinceLight = Stopwatch.StartNew();
        static string lastCam;
        static int errors;
        static string lastError;

        // Manual mode: changes are only noted, and sent when the user asks (pushing).
        static bool pushing;
        static Client greeted;
        static string lastMode;
        // For the panel in Rhino.
        public static int WaitingNow { get; private set; }
        public static bool OtherWaiting { get; private set; }
        static readonly Stopwatch sinceMode = Stopwatch.StartNew();
        static bool? live;
        public static bool Live
        {
            get
            {
                if (live == null)
                    live = RhinderPlugIn.Instance == null || RhinderPlugIn.Instance.Settings.GetBool("Live", true);
                return live.Value;
            }
            set
            {
                live = value;
                var plugin = RhinderPlugIn.Instance;
                if (plugin != null) { plugin.Settings.SetBool("Live", value); plugin.SaveSettings(); }
            }
        }
        public static bool Connected { get { var c = client; return c != null && !c.Dead; } }
        public static void Update() { pushing = true; }

        // Layers (with their sublayers) the user does not want in Blender. Remembered between sessions.
        static HashSet<Guid> skip;
        public static HashSet<Guid> Skip
        {
            get
            {
                if (skip != null) return skip;
                skip = new HashSet<Guid>();
                var plugin = RhinderPlugIn.Instance;
                if (plugin != null)
                    foreach (var s in plugin.Settings.GetStringList("SkipLayers", new string[0]))
                    { Guid id; if (Guid.TryParse(s, out id)) skip.Add(id); }
                return skip;
            }
        }

        public static void SkipChanged()
        {
            var plugin = RhinderPlugIn.Instance;
            if (plugin != null)
            {
                var list = new List<string>();
                foreach (var id in Skip) list.Add(id.ToString());
                plugin.Settings.SetStringList("SkipLayers", list.ToArray());
                plugin.SaveSettings();
            }
            // Start over: Blender keeps what is still wanted and drops the rest.
            serial = 0;
        }

        static bool Skipped(RhinoDoc doc, RhinoObject o)
        {
            if (Skip.Count == 0) return false;
            var l = doc.Layers.FindIndex(o.Attributes.LayerIndex);
            while (l != null)
            {
                if (Skip.Contains(l.Id)) return true;
                if (l.ParentLayerId == Guid.Empty) return false;
                l = doc.Layers.FindId(l.ParentLayerId);
            }
            return false;
        }

        public static bool Running { get { return listener != null; } }

        public static string Status()
        {
            if (!Running) return "Rhinder is off. Type Rhinder to turn it on.";
            var c = client;
            string s = c == null || c.Dead ? "on, waiting for Blender to connect"
                                           : "on, connected, " + (Live ? "Live, " : "Manual, ") + ObjectCount() + " objects sent, " + (dirty.Count + dirtyGroups.Count) + " waiting";
            if (errors > 0) s += ". Objects that could not be sent: " + errors + " (" + lastError + ")";
            return "Rhinder is " + s + ".";
        }

        public static string Start()
        {
            try
            {
                var l = new TcpListener(IPAddress.Loopback, Port);
                l.ExclusiveAddressUse = true;
                l.Start();
                listener = l;
            }
            catch (SocketException ex)
            {
                return ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? "another Rhino window already has it on." : ex.Message;
            }
            Hook(true);
            var t = new Thread(Accept) { IsBackground = true, Name = "Rhinder listener" };
            t.Start(listener);
            timer = new Timer(OnTimer, null, TickMs, TickMs);
            return null;
        }

        public static void Stop()
        {
            if (listener == null) return;
            Hook(false);
            timer.Dispose(); timer = null;
            listener.Stop(); listener = null;
            var c = client; client = null;
            if (c != null) c.Close();
            Reset();
            docKey = null; serial = 0;
            pushing = false; greeted = null;
        }

        static void Accept(object o)
        {
            var l = (TcpListener)o;
            while (true)
            {
                TcpClient t;
                try { t = l.AcceptTcpClient(); } catch (Exception) { return; }
                var c = new Client(t);
                new Thread(() =>
                {
                    c.Run();
                }) { IsBackground = true, Name = "Rhinder reader" }.Start();
                // Become the current client only once it has said a valid hello.
                new Thread(() =>
                {
                    for (int i = 0; i < 100 && !c.Dead; i++)
                    {
                        if (Volatile.Read(ref c.Hello) != null)
                        {
                            var old = client; client = c;
                            if (old != null) old.Close();
                            return;
                        }
                        Thread.Sleep(50);
                    }
                    if (client != c) c.Close();
                }) { IsBackground = true }.Start();
            }
        }

        static void OnTimer(object state)
        {
            if (client == null || Interlocked.Exchange(ref tickQueued, 1) == 1) return;
            try { RhinoApp.InvokeOnUiThread(new Action(Tick)); }
            catch (Exception) { Interlocked.Exchange(ref tickQueued, 0); }
        }

        // ---- Rhino events: only note what changed --------------------------------

        static void Hook(bool on)
        {
            RhinoDoc.AddRhinoObject -= OnObj; RhinoDoc.DeleteRhinoObject -= OnObj;
            RhinoDoc.UndeleteRhinoObject -= OnObj; RhinoDoc.ReplaceRhinoObject -= OnReplace;
            RhinoDoc.ModifyObjectAttributes -= OnAttr; RhinoDoc.LayerTableEvent -= OnLayer;
            RhinoDoc.MaterialTableEvent -= OnMaterial; RhinoDoc.RenderMaterialsTableEvent -= OnRenderMat;
            RhinoDoc.InstanceDefinitionTableEvent -= OnDef; RhinoDoc.DocumentPropertiesChanged -= OnProps;
            if (!on) return;
            RhinoDoc.AddRhinoObject += OnObj; RhinoDoc.DeleteRhinoObject += OnObj;
            RhinoDoc.UndeleteRhinoObject += OnObj; RhinoDoc.ReplaceRhinoObject += OnReplace;
            RhinoDoc.ModifyObjectAttributes += OnAttr; RhinoDoc.LayerTableEvent += OnLayer;
            RhinoDoc.MaterialTableEvent += OnMaterial; RhinoDoc.RenderMaterialsTableEvent += OnRenderMat;
            RhinoDoc.InstanceDefinitionTableEvent += OnDef; RhinoDoc.DocumentPropertiesChanged += OnProps;
        }

        static void Mark(RhinoObject o)
        {
            if (o == null || o.Document == null || o.Document.RuntimeSerialNumber != serial) return;
            if (o.IsInstanceDefinitionGeometry) { DefsChanged(); return; }
            dirty.Add(o.Id);
        }
        static void DefsChanged() { defs.Clear(); instancesDirty = true; }
        static bool instancesDirty;

        static void OnObj(object s, RhinoObjectEventArgs e)
        {
            if (e.TheObject != null && e.TheObject.Document != null) Mark(e.TheObject);
            else dirty.Add(e.ObjectId);
        }
        static void OnReplace(object s, RhinoReplaceObjectEventArgs e)
        {
            if (e.Document != null && e.Document.RuntimeSerialNumber == serial) dirty.Add(e.ObjectId);
        }
        static void OnAttr(object s, RhinoModifyObjectAttributesEventArgs e) { Mark(e.RhinoObject); }
        static void LightChanged() { checkLight = true; sinceLight.Restart(); }
        static void OnLayer(object s, Rhino.DocObjects.Tables.LayerTableEventArgs e)
        {
            if (e.EventType != Rhino.DocObjects.Tables.LayerTableEventType.Current) LightChanged();
        }
        static void OnMaterial(object s, Rhino.DocObjects.Tables.MaterialTableEventArgs e) { LightChanged(); }
        static void OnRenderMat(object s, EventArgs e) { LightChanged(); }
        static void OnDef(object s, Rhino.DocObjects.Tables.InstanceDefinitionTableEventArgs e) { DefsChanged(); }
        static void OnProps(object s, DocumentEventArgs e)
        {
            // Units may have changed: rebuild everything, unchanged geometry is not sent again.
            if (e.Document != null && e.Document.RuntimeSerialNumber == serial) { defs.Clear(); dirtyAll = true; }
        }

        static void Reset()
        {
            dirty.Clear(); sent.Clear(); geoUse.Clear(); sentMats.Clear(); defs.Clear();
            merged.Clear(); groupOf.Clear(); members.Clear(); memberLight.Clear(); dirtyGroups.Clear();
            dirtyAll = checkLight = instancesDirty = sentAny = false;
            lastCam = null; errors = 0; lastError = null;
        }

        // ---- main loop -----------------------------------------------------------

        static void Tick()
        {
            try { Work(); }
            catch (Exception ex) { errors++; lastError = ex.Message; }
            finally { Interlocked.Exchange(ref tickQueued, 0); }
        }

        static void Work()
        {
            var c = client;
            if (c == null || c.Dead || c.Busy || Command.InCommand()) return;
            var doc = RhinoDoc.ActiveDoc;
            if (doc == null || doc.IsOpening || doc.IsHeadless) return;

            string key = string.IsNullOrEmpty(doc.Path)
                ? "unsaved-" + Process.GetCurrentProcess().Id + "-" + doc.RuntimeSerialNumber
                : doc.Path.ToLowerInvariant();
            // Connecting always brings Blender up to date, in Manual mode too.
            if (c != greeted) { greeted = c; pushing = true; lastMode = null; }
            string word;
            while (c.Words.TryDequeue(out word))
            {
                if (word == "!live") Live = true;
                else if (word == "!manual") Live = false;
                else if (word == "!update") pushing = true;
                else if (word == "!camera off") c.Camera = false;
                else if (word == "!camera on") { c.Camera = true; lastCam = null; }
            }
            if (Live || pushing) Push(c, doc, key);
            SendMode(c, doc, key);
            if (c.Camera) SendCamera(c, doc);
        }

        // Tells Blender which mode is on and how much is waiting.
        static void SendMode(Client c, RhinoDoc doc, string key)
        {
            if (lastMode != null && sinceMode.ElapsedMilliseconds < 300) return;
            sinceMode.Restart();
            int waiting = 0; bool other = false;
            if (!Live && !pushing)
            {
                var hello = Volatile.Read(ref c.Hello);
                if (hello != null && Matches(hello)) { Interlocked.CompareExchange(ref c.Hello, null, hello); hello = null; }
                other = hello != null || serial != doc.RuntimeSerialNumber || key != docKey
                      || checkLight || instancesDirty || dirtyAll;
                if (serial == doc.RuntimeSerialNumber) waiting = Waiting(doc);
            }
            WaitingNow = waiting; OtherWaiting = other;
            string s = Live + "|" + waiting + "|" + other;
            if (s == lastMode) return;
            lastMode = s;
            c.Send(new Dictionary<string, object> { { "t", "mode" }, { "live", Live }, { "waiting", waiting }, { "other", other } });
        }

        // Curves, points and the like are noted too, but never sent, so do not count them.
        static int Waiting(RhinoDoc doc)
        {
            if (dirty.Count > 5000) return dirty.Count;
            int n = 0;
            foreach (var id in dirty)
            {
                if (sent.ContainsKey(id) || groupOf.ContainsKey(id)) { n++; continue; }
                var o = doc.Objects.FindId(id);
                if (o != null && !o.IsDeleted && Sendable(o) && !Skipped(doc, o)) n++;
            }
            return n;
        }

        // True when Blender (after an undo there, say) still holds exactly what was sent.
        static bool Matches(Dictionary<string, Dictionary<string, string[]>> have)
        {
            Dictionary<string, string[]> mine;
            if (docKey == null || !have.TryGetValue(docKey, out mine) || mine.Count != sent.Count) return false;
            foreach (var kv in mine)
            {
                Guid id; Sent s;
                if (kv.Value.Length < 2 || !Guid.TryParse(kv.Key, out id) || !sent.TryGetValue(id, out s)
                    || s.Geo != kv.Value[0] || s.Head != kv.Value[1]) return false;
            }
            return true;
        }

        static void Push(Client c, RhinoDoc doc, string key)
        {
            var hello = Interlocked.Exchange(ref c.Hello, null);
            if (hello != null || serial != doc.RuntimeSerialNumber || key != docKey)
                Begin(c, doc, key, hello);

            if (instancesDirty)
            {
                instancesDirty = false;
                foreach (var o in Objects(doc)) if (o is InstanceObject) dirty.Add(o.Id);
            }
            if (dirtyAll) { dirtyAll = false; foreach (var o in Objects(doc)) dirty.Add(o.Id); }
            // Wait for a pause, so dragging a colour slider stays smooth.
            if (checkLight && (pushing || sinceLight.ElapsedMilliseconds > 300)) { checkLight = false; CheckLight(c, doc); }

            if (dirty.Count > 0)
            {
                var clock = Stopwatch.StartNew();
                foreach (var id in new List<Guid>(dirty))
                {
                    dirty.Remove(id);
                    try { SendObject(c, doc, id); }
                    catch (Exception ex) { errors++; lastError = ex.Message; }
                    if (clock.ElapsedMilliseconds > BudgetMs || c.Busy) break;
                }
            }
            if (dirty.Count == 0 && dirtyGroups.Count > 0)
            {
                var clock = Stopwatch.StartNew();
                foreach (var g in new List<Guid>(dirtyGroups))
                {
                    if (clock.ElapsedMilliseconds > BudgetMs || c.Busy) break;
                    dirtyGroups.Remove(g);
                    try { SendGroup(c, doc, g); }
                    catch (Exception ex) { errors++; lastError = ex.Message; }
                }
            }
            if (dirty.Count == 0 && dirtyGroups.Count == 0 && (sentAny || pushing))
            {
                sentAny = pushing = false;
                c.Send(new Dictionary<string, object> { { "t", "end" }, { "count", ObjectCount() } });
            }
        }

        static IEnumerable<RhinoObject> Objects(RhinoDoc doc)
        {
            var st = new ObjectEnumeratorSettings
            {
                NormalObjects = true, LockedObjects = true, HiddenObjects = true,
                DeletedObjects = false, IdefObjects = false, IncludeLights = false,
                ActiveObjects = true, ReferenceObjects = true,
                ObjectTypeFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.SubD
                                 | ObjectType.Mesh | ObjectType.InstanceReference
            };
            foreach (var o in doc.Objects.GetObjectList(st)) if (!Skipped(doc, o)) yield return o;
        }

        public static int ObjectCount()
        {
            int n = groupOf.Count;
            foreach (var id in sent.Keys) if (!members.ContainsKey(id)) n++;
            return n;
        }

        static void FindMergedLayers(RhinoDoc doc)
        {
            var count = new Dictionary<int, int>();
            foreach (var o in Objects(doc))
            {
                if (o is InstanceObject) continue;
                int n; count.TryGetValue(o.Attributes.LayerIndex, out n);
                count[o.Attributes.LayerIndex] = n + 1;
            }
            foreach (var kv in count) if (kv.Value > MergeOver) merged[kv.Key] = (kv.Value + PerPiece - 1) / PerPiece;
        }

        // The merged piece an object belongs to, or empty. The same object always lands in the same piece.
        static Guid GroupFor(RhinoDoc doc, RhinoObject o)
        {
            int pieces;
            if (o is InstanceObject || !merged.TryGetValue(o.Attributes.LayerIndex, out pieces)) return Guid.Empty;
            uint bucket = BitConverter.ToUInt32(o.Id.ToByteArray(), 0) % (uint)pieces;
            string key = doc.Layers[o.Attributes.LayerIndex].Id + "|" + pieces + "|" + bucket;
            using (var md5 = MD5.Create()) return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes(key)));
        }

        static void SendGroup(Client c, RhinoDoc doc, Guid gid)
        {
            Sent before; sent.TryGetValue(gid, out before);
            var ids = new List<Guid>(members[gid]);
            ids.Sort();
            var pieces = new List<Piece>();
            string layer = null, leaf = null;
            foreach (var id in ids)
            {
                var o = doc.Objects.FindId(id);
                if (o == null) continue;
                memberLight[id] = LightKey(doc, o).GetHashCode();
                if (!IsVisible(doc, o)) continue;
                if (layer == null) { layer = LayerPath(doc, o); leaf = doc.Layers[o.Attributes.LayerIndex].Name; }
                Pieces(c, doc, o, pieces);
            }
            var b = Build(pieces, RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Meters));
            if (b == null)
            {
                if (ids.Count == 0) { members.Remove(gid); if (before != null) { Forget(gid); Out(c, new Dictionary<string, object> { { "t", "del" }, { "id", gid.ToString() } }); } }
                else if (before != null && before.Head != "hidden")
                { before.Head = "hidden"; Out(c, new Dictionary<string, object> { { "t", "hide" }, { "id", gid.ToString() } }); }
                return;
            }
            var h = new Dictionary<string, object> {
                { "t", "obj" }, { "id", gid.ToString() }, { "name", leaf + " (merged)" },
                { "layer", layer }, { "geo", b.Geo }, { "m", null } };
            string head = Hash(JsonSerializer.SerializeToUtf8Bytes(h));
            if (before != null && before.Head == head && before.Geo == b.Geo) return;
            if (!geoUse.ContainsKey(b.Geo)) Out(c, b.Header, b.Body);
            h["head"] = head;
            Out(c, h);
            Remember(gid, new Sent { Geo = b.Geo, Head = head });
        }

        static bool Sendable(RhinoObject o)
        {
            const ObjectType ok = ObjectType.Brep | ObjectType.Extrusion | ObjectType.SubD
                                | ObjectType.Mesh | ObjectType.InstanceReference;
            return (o.ObjectType & ok) != 0;
        }

        static void Begin(Client c, RhinoDoc doc, string key,
                          Dictionary<string, Dictionary<string, string[]>> have)
        {
            // Same document under a new name (first save, Save As): keep Blender's copy.
            string prev = serial == doc.RuntimeSerialNumber && docKey != key ? docKey : null;
            if (prev != null && have == null) { docKey = key; SendBegin(c, doc, prev); return; }

            Reset();
            serial = doc.RuntimeSerialNumber; docKey = key;
            Dictionary<string, string[]> mine = null;
            if (have != null && !have.TryGetValue(key, out mine) && prev != null) have.TryGetValue(prev, out mine);
            if (mine != null)
                foreach (var kv in mine)
                {
                    Guid id;
                    if (kv.Value.Length < 2 || !Guid.TryParse(kv.Key, out id)) continue;
                    Remember(id, new Sent { Geo = kv.Value[0], Head = kv.Value[1] });
                }
            FindMergedLayers(doc);
            SendBegin(c, doc, prev);
            dirtyAll = true; sentAny = true;
        }

        static void SendBegin(Client c, RhinoDoc doc, string prev)
        {
            var live = new HashSet<Guid>();
            foreach (var o in Objects(doc))
            {
                var g = GroupFor(doc, o);
                live.Add(g == Guid.Empty ? o.Id : g);
            }
            var ids = new List<string>(live.Count);
            foreach (var id in live) ids.Add(id.ToString());
            foreach (var id in new List<Guid>(sent.Keys)) if (!live.Contains(id)) Forget(id);
            c.Send(new Dictionary<string, object> {
                { "t", "begin" }, { "doc", docKey }, { "prev", prev },
                { "title", string.IsNullOrEmpty(doc.Name) ? "Untitled" : Path.GetFileNameWithoutExtension(doc.Name) },
                { "ids", ids } });
        }

        // ---- what Blender holds ----------------------------------------------------

        static void Remember(Guid id, Sent s)
        {
            int n; geoUse.TryGetValue(s.Geo, out n); geoUse[s.Geo] = n + 1;
            Forget(id);
            sent[id] = s;
        }
        static void Forget(Guid id)
        {
            Sent old;
            if (!sent.TryGetValue(id, out old)) return;
            sent.Remove(id);
            if (--geoUse[old.Geo] <= 0) geoUse.Remove(old.Geo);
        }

        // ---- objects ---------------------------------------------------------------

        static bool IsVisible(RhinoDoc doc, RhinoObject o)
        {
            if (o.IsHidden) return false;
            var l = doc.Layers.FindIndex(o.Attributes.LayerIndex);
            while (l != null)
            {
                if (!l.IsVisible) return false;
                if (l.ParentLayerId == Guid.Empty) break;
                l = doc.Layers.FindId(l.ParentLayerId);
            }
            return true;
        }

        static string LayerPath(RhinoDoc doc, RhinoObject o)
        {
            var l = doc.Layers.FindIndex(o.Attributes.LayerIndex);
            return l == null ? "Default" : l.FullPath;
        }

        // A cheap summary of everything except geometry.
        static string LightKey(RhinoDoc doc, RhinoObject o)
        {
            var sb = new StringBuilder();
            sb.Append(IsVisible(doc, o)).Append('|').Append(LayerPath(doc, o)).Append('|').Append(o.Name).Append('|');
            sb.Append(MatKey(o.GetMaterial(true)));
            if (o.HasSubobjectMaterials)
                foreach (var ci in o.SubobjectMaterialComponents) sb.Append(',').Append(ci.Index).Append(MatKey(o.GetMaterial(ci)));
            return sb.ToString();
        }

        // After a layer or material edit: resend looks, and only rebuild objects that changed.
        static void CheckLight(Client c, RhinoDoc doc)
        {
            defs.Clear();
            foreach (var o in Objects(doc))
            {
                if (dirty.Contains(o.Id)) continue;
                Guid g; int was;
                if (groupOf.TryGetValue(o.Id, out g))
                {
                    if (!memberLight.TryGetValue(o.Id, out was) || was != LightKey(doc, o).GetHashCode()) dirty.Add(o.Id);
                    else UseMaterial(c, o.GetMaterial(true));
                    continue;
                }
                Sent s;
                if (o is InstanceObject || !sent.TryGetValue(o.Id, out s) || s.Light != LightKey(doc, o)) { dirty.Add(o.Id); continue; }
                UseMaterial(c, o.GetMaterial(true));
                if (o.HasSubobjectMaterials)
                    foreach (var ci in o.SubobjectMaterialComponents) UseMaterial(c, o.GetMaterial(ci));
            }
        }

        static void SendObject(Client c, RhinoDoc doc, Guid id)
        {
            var o = doc.Objects.FindId(id);
            bool usable = o != null && !o.IsDeleted && !o.IsInstanceDefinitionGeometry && Sendable(o) && !Skipped(doc, o);
            Guid was, now = usable ? GroupFor(doc, o) : Guid.Empty;
            if (groupOf.TryGetValue(id, out was) && was != now)
            {
                groupOf.Remove(id); memberLight.Remove(id);
                members[was].Remove(id); dirtyGroups.Add(was);
            }
            if (now != Guid.Empty)
            {
                HashSet<Guid> set;
                if (!members.TryGetValue(now, out set)) members[now] = set = new HashSet<Guid>();
                set.Add(id); groupOf[id] = now; dirtyGroups.Add(now);
                if (sent.ContainsKey(id)) { Forget(id); Out(c, new Dictionary<string, object> { { "t", "del" }, { "id", id.ToString() } }); }
                return;
            }
            if (!usable || o.IsDeleted || o.IsInstanceDefinitionGeometry || !Sendable(o))
            {
                if (sent.ContainsKey(id)) { Forget(id); Out(c, new Dictionary<string, object> { { "t", "del" }, { "id", id.ToString() } }); }
                return;
            }
            Sent before; sent.TryGetValue(id, out before);
            if (!IsVisible(doc, o))
            {
                // Hidden things Blender does not have yet can wait until they are shown.
                if (before == null || before.Head == "hidden") return;
                before.Head = "hidden"; before.Light = LightKey(doc, o);
                Out(c, new Dictionary<string, object> { { "t", "hide" }, { "id", id.ToString() } });
                return;
            }

            double unit = RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Meters);
            double[] matrix = null;
            Built b;
            var inst = o as InstanceObject;
            if (inst != null)
            {
                var xf = inst.InstanceXform;
                bool plain = IsPlain(xf);
                string defKey = inst.InstanceDefinition.Id + (plain ? "" : "|" + id);
                if (!plain || !defs.TryGetValue(defKey, out b))
                {
                    var pieces = new List<Piece>();
                    Collect(c, doc, inst.InstanceDefinition, plain ? Transform.Identity : xf, pieces, 0);
                    b = Build(pieces, unit);
                    if (plain) defs[defKey] = b;
                }
                if (plain) matrix = ToArray(xf, unit);
            }
            else
            {
                var pieces = new List<Piece>();
                Pieces(c, doc, o, pieces);
                b = Build(pieces, unit);
            }
            if (b == null)
            {
                if (before != null) { Forget(id); Out(c, new Dictionary<string, object> { { "t", "del" }, { "id", id.ToString() } }); }
                return;
            }

            string name = !string.IsNullOrEmpty(o.Name) ? o.Name
                        : inst != null ? inst.InstanceDefinition.Name
                        : o.ObjectType + " " + id.ToString().Substring(0, 8);
            var h = new Dictionary<string, object> {
                { "t", "obj" }, { "id", id.ToString() }, { "name", name },
                { "layer", LayerPath(doc, o) }, { "geo", b.Geo }, { "m", matrix } };
            string head = Hash(JsonSerializer.SerializeToUtf8Bytes(h));
            string light = LightKey(doc, o);
            if (before != null && before.Head == head && before.Geo == b.Geo) { before.Light = light; return; }

            if (!geoUse.ContainsKey(b.Geo)) Out(c, b.Header, b.Body);
            h["head"] = head;
            Out(c, h);
            Remember(id, new Sent { Geo = b.Geo, Head = head, Light = light });
        }

        static void Out(Client c, object header, byte[] body = null) { sentAny = true; c.Send(header, body); }

        // Blender objects can hold move, rotate, scale and mirror, but not shear.
        static bool IsPlain(Transform x)
        {
            var a = new Vector3d(x.M00, x.M10, x.M20);
            var b = new Vector3d(x.M01, x.M11, x.M21);
            var d = new Vector3d(x.M02, x.M12, x.M22);
            if (!a.Unitize() || !b.Unitize() || !d.Unitize()) return false;
            return Math.Abs(a * b) < 1e-6 && Math.Abs(b * d) < 1e-6 && Math.Abs(a * d) < 1e-6;
        }

        static double[] ToArray(Transform x, double u)
        {
            return new[] { x.M00, x.M01, x.M02, x.M03 * u,
                           x.M10, x.M11, x.M12, x.M13 * u,
                           x.M20, x.M21, x.M22, x.M23 * u, 0.0, 0.0, 0.0, 1.0 };
        }

        static void Collect(Client c, RhinoDoc doc, InstanceDefinition def, Transform xf, List<Piece> into, int depth)
        {
            if (def == null || depth > 20) return;
            foreach (var o in def.GetObjects())
            {
                if (o == null || !IsVisible(doc, o)) continue;
                var nested = o as InstanceObject;
                if (nested != null) { Collect(c, doc, nested.InstanceDefinition, xf * nested.InstanceXform, into, depth + 1); continue; }
                if (!Sendable(o)) continue;
                int first = into.Count;
                Pieces(c, doc, o, into);
                if (!xf.IsIdentity)
                    for (int i = first; i < into.Count; i++)
                    {
                        var m = into[i].Mesh.DuplicateMesh();
                        m.Transform(xf);
                        into[i].Mesh = m;
                    }
            }
        }

        static void Pieces(Client c, RhinoDoc doc, RhinoObject o, List<Piece> into)
        {
            Mesh[] meshes;
            var own = o.Geometry as Mesh;
            if (own != null) meshes = new[] { own };
            else
            {
                meshes = o.GetMeshes(MeshType.Render);
                if (meshes == null || meshes.Length == 0)
                {
                    var mp = o.GetRenderMeshParameters() ?? doc.GetMeshingParameters(doc.MeshingParameterStyle);
                    var brep = o.Geometry as Brep;
                    var ext = o.Geometry as Extrusion;
                    var subd = o.Geometry as SubD;
                    if (ext != null) brep = ext.ToBrep(true);
                    if (brep != null) meshes = Mesh.CreateFromBrep(brep, mp);
                    else if (subd != null) meshes = new[] { Mesh.CreateFromSubD(subd) };
                }
            }
            if (meshes == null) return;

            string main = UseMaterial(c, o.GetMaterial(true));
            Dictionary<int, string> perFace = null;
            if (o.HasSubobjectMaterials)
            {
                perFace = new Dictionary<int, string>();
                foreach (var ci in o.SubobjectMaterialComponents)
                    if (ci.ComponentIndexType == ComponentIndexType.BrepFace) perFace[ci.Index] = UseMaterial(c, o.GetMaterial(ci));
                var b = o.Geometry as Brep;
                if (b == null && o.Geometry is Extrusion) b = ((Extrusion)o.Geometry).ToBrep(true);
                if (b == null || b.Faces.Count != meshes.Length) perFace = null;
            }
            for (int i = 0; i < meshes.Length; i++)
            {
                if (meshes[i] == null || meshes[i].Faces.Count == 0) continue;
                string mat;
                if (perFace == null || !perFace.TryGetValue(i, out mat)) mat = main;
                into.Add(new Piece { Mesh = meshes[i], Mat = mat });
            }
        }

        static Built Build(List<Piece> pieces, double unit)
        {
            int nv = 0, nf = 0;
            bool uv = pieces.Count > 0;
            foreach (var p in pieces)
            {
                nv += p.Mesh.Vertices.Count; nf += p.Mesh.Faces.Count;
                if (p.Mesh.TextureCoordinates.Count != p.Mesh.Vertices.Count) uv = false;
            }
            if (nf == 0) return null;

            var b = new Built();
            var verts = new float[nv * 3]; var normals = new float[nv * 3];
            var faces = new int[nf * 4]; var slots = new int[nf];
            var uvs = uv ? new float[nv * 2] : new float[0];
            int v = 0, f = 0;
            foreach (var p in pieces)
            {
                var m = p.Mesh;
                int count = m.Vertices.Count, fc = m.Faces.Count;
                if (m.Normals.Count != count) { m = m.DuplicateMesh(); m.Normals.ComputeNormals(); }
                int slot = b.Mats.IndexOf(p.Mat);
                if (slot < 0) { slot = b.Mats.Count; b.Mats.Add(p.Mat); }
                if (!m.Vertices.UseDoublePrecisionVertices)
                {
                    var fv = m.Vertices.ToFloatArray();
                    for (int i = 0; i < count * 3; i++) verts[v * 3 + i] = (float)(fv[i] * unit);
                }
                else for (int i = 0; i < count; i++)
                {
                    var q = m.Vertices.Point3dAt(i);
                    int k = (v + i) * 3;
                    verts[k] = (float)(q.X * unit); verts[k + 1] = (float)(q.Y * unit); verts[k + 2] = (float)(q.Z * unit);
                }
                Array.Copy(m.Normals.ToFloatArray(), 0, normals, v * 3, count * 3);
                if (uv) Array.Copy(m.TextureCoordinates.ToFloatArray(), 0, uvs, v * 2, count * 2);
                var fi = m.Faces.ToIntArray(false);
                for (int i = 0; i < fc * 4; i++) faces[f * 4 + i] = fi[i] + v;
                for (int i = 0; i < fc; i++) slots[f + i] = slot;
                v += count; f += fc;
            }
            b.Body = new byte[(verts.Length + normals.Length + uvs.Length + faces.Length + slots.Length) * 4];
            int at = 0;
            foreach (Array a in new Array[] { verts, normals, uvs, faces, slots })
            { Buffer.BlockCopy(a, 0, b.Body, at, a.Length * 4); at += a.Length * 4; }
            b.Geo = Hash(b.Body, Encoding.UTF8.GetBytes(string.Join("|", b.Mats)));
            b.Header = new Dictionary<string, object> {
                { "t", "geo" }, { "geo", b.Geo }, { "nv", nv }, { "nf", nf }, { "uv", uv }, { "mats", b.Mats } };
            return b;
        }

        static string Hash(params byte[][] parts)
        {
            using (var md5 = MD5.Create())
            {
                foreach (var p in parts) md5.TransformBlock(p, 0, p.Length, null, 0);
                md5.TransformFinalBlock(new byte[0], 0, 0);
                return BitConverter.ToString(md5.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        // ---- materials ---------------------------------------------------------------

        static string MatKey(Material m)
        {
            if (m == null || m.Index < 0 && m.RenderMaterialInstanceId == Guid.Empty) return "default";
            return (m.RenderMaterialInstanceId != Guid.Empty ? m.RenderMaterialInstanceId : m.Id).ToString();
        }

        static double[] Rgb(Color4f c) { return new double[] { c.R, c.G, c.B }; }

        static string UseMaterial(Client c, Material source)
        {
            string key = MatKey(source);
            var h = new Dictionary<string, object> { { "t", "mat" }, { "key", key } };
            if (key == "default")
            {
                h["name"] = "Rhino Default"; h["color"] = new[] { 0.8, 0.8, 0.8 }; h["metallic"] = 0.0;
                h["roughness"] = 0.6; h["opacity"] = 1.0; h["ior"] = 1.45; h["emission"] = new[] { 0.0, 0.0, 0.0 };
            }
            else
            {
                var m = new Material(source);
                string tex = null; double[] rep = null, off = null;
                var t = source.GetTexture(TextureType.PBR_BaseColor) ?? source.GetBitmapTexture();
                if (t != null && t.Enabled)
                {
                    string p = t.FileReference == null ? t.FileName : t.FileReference.FullPath;
                    if (!string.IsNullOrEmpty(p) && File.Exists(p))
                    { tex = p; rep = new[] { t.Repeat.X, t.Repeat.Y }; off = new[] { t.Offset.X, t.Offset.Y }; }
                }
                if (!m.IsPhysicallyBased) m.ToPhysicallyBased();
                var pbr = m.PhysicallyBased;
                h["name"] = string.IsNullOrEmpty(source.Name) ? "Rhino Material" : source.Name;
                h["color"] = Rgb(pbr.BaseColor); h["metallic"] = pbr.Metallic; h["roughness"] = pbr.Roughness;
                h["opacity"] = pbr.Opacity; h["ior"] = pbr.OpacityIOR; h["emission"] = Rgb(pbr.Emission);
                h["tex"] = tex; h["repeat"] = rep; h["offset"] = off;
            }
            string hash = Hash(JsonSerializer.SerializeToUtf8Bytes(h));
            string old;
            if (sentMats.TryGetValue(key, out old) && old == hash) return key;
            sentMats[key] = hash;
            h["hash"] = hash;
            Out(c, h);
            return key;
        }

        // ---- camera --------------------------------------------------------------------

        static void SendCamera(Client c, RhinoDoc doc)
        {
            var view = doc.Views.ActiveView;
            if (view == null || view is RhinoPageView) return;
            var vp = view.ActiveViewport;
            // Top, Front and similar views would throw the Blender camera around.
            if (!vp.IsPerspectiveProjection) return;
            double l, r, b, t, n, f;
            if (!vp.GetFrustum(out l, out r, out b, out t, out n, out f) || n <= 0) return;
            double u = RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Meters);
            var p = vp.CameraLocation; var d = vp.CameraDirection; var up = vp.CameraUp;
            d.Unitize(); up.Unitize();
            var h = new Dictionary<string, object> {
                { "t", "cam" }, { "loc", new[] { p.X * u, p.Y * u, p.Z * u } },
                { "dir", new[] { d.X, d.Y, d.Z } }, { "up", new[] { up.X, up.Y, up.Z } },
                { "hfov", 2 * Math.Atan((r - l) / 2 / n) } };
            string s = JsonSerializer.Serialize(h);
            if (s == lastCam) return;
            lastCam = s;
            c.Send(h);
        }
    }
}
