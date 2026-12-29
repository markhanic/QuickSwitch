// QuickSwitch: a tray menu, hotkeys and profiles for the primary display and default sound devices.
// Written for the C# 5 compiler that ships with Windows (see build.ps1).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle(App.Name)]
[assembly: System.Reflection.AssemblyProduct(App.Name)]
[assembly: System.Reflection.AssemblyVersion(App.Version)]

static class App
{
    public const string Name = "QuickSwitch", Version = "1.2.2";
    public static readonly int CloseMessage = RegisterWindowMessage(Name + ".Close"); // sent by the setup
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterWindowMessage(string name);
}

// Settings are kept next to the exe, or in AppData if that folder can't be written to, such as Program Files.
static class Store
{
    static string folder;

    public static string Folder
    {
        get
        {
            if (folder != null) return folder;
            string test = Path.Combine(Application.StartupPath, "QuickSwitch." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (File.Create(test, 1, FileOptions.DeleteOnClose)) { }
                return folder = Application.StartupPath;
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            string own = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuickSwitch");
            Directory.CreateDirectory(own);
            return folder = own;
        }
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Ui.EnablePerScreenScaling();
        if (args.Length == 2 && args[0] == "--selftest") return SelfTest(args[1]);

        if (args.Length == 1 && args[0] == "--startup-on") { Startup.Set(true); return 0; }

        int result;
        if (Setup.Handles(args, out result)) return result;

        bool first;
        using (new Mutex(true, App.Name + ".SingleInstance", out first))
        {
            if (!first) return 0;
            Application.EnableVisualStyles();
            Startup.FollowMove();
            // Icons can have been moved in ways that aren't noticed, or just after a switch.
            Microsoft.Win32.SystemEvents.SessionEnding += delegate { IconKeeper.OnExit(); };
            IconKeeper.Start(args.Length == 1 && args[0] == "--restore-icons");
            ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(5000); Updater.CleanUp(); }); // after an update
            using (var tray = new Tray())
            {
                if (args.Length == 1 && args[0] == Setup.Updated) tray.ShowUpdated();
                Application.Run();
            }
            IconKeeper.OnExit();
            if (SetupGuard.Enabled) SoundLock.Release();
        }
        return 0;
    }

    // Lists devices and exercises the switching calls without changing anything.
    static int SelfTest(string reportPath)
    {
        var log = new StringBuilder();
        int failures = 0;
        try
        {
            foreach (var d in Displays.List())
            {
                int rc = Displays.MakePrimary(d, true);
                if (rc != 0) failures++;
                log.AppendLine("display: " + d.Name + " primary=" + d.IsPrimary + " validate=" + rc);
            }
            foreach (var flow in new[] { Flow.Output, Flow.Input })
                foreach (var a in Audio.List(flow))
                {
                    string result = "";
                    if (a.IsDefault) { Audio.SetDefault(flow, a.Id); result = " re-set=ok"; }
                    log.AppendLine(flow + ": " + a.Name + " default=" + a.IsDefault + " calls=" + (a.Id == Audio.DefaultId(flow, 2)) + result);
                }
        }
        catch (Exception ex) { failures++; log.AppendLine(ex.ToString()); }
        log.AppendLine("failures=" + failures);
        File.WriteAllText(reportPath, log.ToString());
        return failures;
    }
}

class Tray : IDisposable
{
    readonly NotifyIcon icon = new NotifyIcon();
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly HotkeyWindow keys = new HotkeyWindow();
    List<Hotkey> hotkeys = new List<Hotkey>();
    List<Profile> profiles = new List<Profile>();
    HashSet<string> hidden = new HashSet<string>(); // keys of menu items the user has hidden
    Form form; // the open settings window, if any
    readonly System.Windows.Forms.Timer soundTimer = new System.Windows.Forms.Timer { Interval = 500 };
    Profile settling;
    int soundTicks;

    public Tray()
    {
        menu.Renderer = new MenuRenderer();
        ShowIcon();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += delegate { ShowIcon(); }; // the scaling can differ
        icon.Text = "QuickSwitch";
        icon.MouseUp += delegate(object s, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left || e.Button == MouseButtons.Right) OpenMenu();
        };
        icon.Visible = true;

        keys.Pressed += OnHotkey;
        soundTimer.Tick += delegate { SettleSound(); };
        IconGrid.Start();
        try { SetupGuard.Start(); }
        catch (Exception) { } // switching still works without it
        string error;
        try
        {
            hidden = Hidden.Load();
            hotkeys = Hotkey.Load();
            profiles = Profile.Load();
            Names.Update(profiles, hotkeys);
            error = keys.Register(AllKeys(hotkeys, profiles));
        }
        catch (Exception ex) { error = ex.Message; }
        if (error != null) icon.ShowBalloonTip(5000, "Some hotkeys aren't working", error, ToolTipIcon.Warning);
    }

    public void ShowUpdated()
    {
        icon.ShowBalloonTip(5000, "QuickSwitch is updated", "You now have version " + App.Version + ".", ToolTipIcon.Info);
    }

    static List<Hotkey> AllKeys(List<Hotkey> hotkeys, List<Profile> profiles)
    {
        var all = new List<Hotkey>(hotkeys);
        foreach (var p in profiles)
            if (p.Keys != Keys.None) all.Add(new Hotkey { Profile = p, Name = p.Name, Keys = p.Keys });
        return all;
    }

    void OnHotkey(Hotkey hotkey)
    {
        if (hotkey.Profile != null) { ApplyProfile(hotkey.Profile); return; }
        SetupGuard.OnOwnSwitch();
        soundTimer.Stop();
        try
        {
            var device = Device.List(hotkey.Kind).Find(d => d.Id == hotkey.Id);
            if (device == null) throw new Exception("It isn't connected right now.");
            if (!device.IsCurrent) device.Switch();
            icon.ShowBalloonTip(2000, Device.Title(hotkey.Kind), device.Name, ToolTipIcon.None);
        }
        catch (Exception ex) { ShowError(hotkey.Name, ex.Message); }
    }

    void ApplyProfile(Profile profile)
    {
        List<string> changed, failed;
        soundTimer.Stop();
        SetupGuard.OnOwnSwitch();
        if (profile.Apply(out changed, out failed)) { settling = profile; soundTicks = 0; soundTimer.Start(); }
        SetupGuard.OnOwnSwitch(); // counts from when the screens are done
        if (failed.Count > 0) ShowError(profile.Name, string.Join("\n", failed.ToArray()));
        else icon.ShowBalloonTip(2000, profile.Name,
            changed.Count == 0 ? "Already active" : string.Join("\n", changed.ToArray()), ToolTipIcon.None);
    }

    // A screen's sound device takes a few seconds to appear after the screen turns on, and Windows may pick another
    // sound device meanwhile. So keep the profile's sound selected for eight seconds.
    void SettleSound()
    {
        List<string> missing;
        try { missing = settling.SettleSound(); }
        catch (Exception) { missing = new List<string>(); } // devices can vanish while being read; try again next time
        if (++soundTicks < 16) return;
        soundTimer.Stop();
        if (missing.Count > 0) ShowError(settling.Name, string.Join(", ", missing.ToArray()) + " isn't connected. Is its screen turned on?");
    }

    void EditHotkeys() { Edit(() => new HotkeyForm(hotkeys, wanted => TrySave(wanted, profiles))); }

    void EditProfiles() { Edit(() => new ProfileForm(profiles, wanted => TrySave(hotkeys, wanted))); }

    void EditNames()
    {
        Edit(() => new RenameForm(profiles));
        Names.Update(profiles, hotkeys);
    }

    bool checking;

    void CheckForUpdates()
    {
        if (form != null) { form.Activate(); return; }
        if (checking) return;
        checking = true;
        var worker = new BackgroundWorker();
        worker.DoWork += delegate(object s, DoWorkEventArgs e) { e.Result = Updater.Find(); };
        worker.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
        {
            checking = false;
            if (e.Error != null) icon.ShowBalloonTip(5000, "Couldn't check for updates", e.Error.Message, ToolTipIcon.Warning);
            else if (e.Result == null) icon.ShowBalloonTip(5000, "QuickSwitch is up to date", "You have the newest version, " + App.Version + ".", ToolTipIcon.Info);
            else Edit(() => new UpdateForm((Updater.Release)e.Result));
        };
        worker.RunWorkerAsync();
    }

    void Edit(Func<Form> create)
    {
        if (form != null) { form.Activate(); return; }
        keys.Clear(); // so the current shortcuts can be typed into the window
        try { using (form = create()) form.ShowDialog(); }
        finally { form = null; keys.Register(AllKeys(hotkeys, profiles)); }
    }

    // Returns an error to show in the window, or null once everything is active and saved.
    string TrySave(List<Hotkey> newHotkeys, List<Profile> newProfiles)
    {
        var all = AllKeys(newHotkeys, newProfiles);
        for (int i = 0; i < all.Count; i++)
            for (int j = 0; j < i; j++)
                if (all[i].Keys == all[j].Keys)
                    return Hotkey.Describe(all[i].Keys) + " is used twice: " + all[j].Name + " and " + all[i].Name;

        string error = keys.Register(all);
        keys.Clear(); // Edit registers them again when the window closes
        if (error != null) return error;
        try
        {
            if (newHotkeys != hotkeys) Hotkey.Save(newHotkeys);
            if (newProfiles != profiles) Profile.Save(newProfiles);
        }
        catch (Exception ex) { return "Couldn't save: " + ex.Message; }
        hotkeys = newHotkeys;
        profiles = newProfiles;
        return null;
    }

    // The menu is filled in first, because its position depends on its final size.
    void OpenMenu()
    {
        Rebuild();
        var at = Ui.Anchor();
        var area = Ui.WorkingArea(at);
        var size = menu.GetPreferredSize(Size.Empty);
        int x = at.X + size.Width <= area.Right ? at.X : at.X - size.Width;
        int y = at.Y - size.Height >= area.Top ? at.Y - size.Height : at.Y;
        x = Math.Max(area.Left, Math.Min(x, area.Right - size.Width));
        y = Math.Max(area.Top, Math.Min(y, area.Bottom - size.Height));
        SetForegroundWindow(keys.Handle); // otherwise clicking elsewhere would not close the menu
        menu.Show(x, y);
    }

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);

    void Rebuild()
    {
        menu.Items.Clear();
        int dpi = Ui.DpiAt(Ui.Anchor());
        menu.Font = Ui.FontFor(dpi, FontStyle.Regular);
        var connected = new List<Device>();
        var errors = new Dictionary<string, string>();
        foreach (string kind in Device.Kinds)
        {
            try { connected.AddRange(Device.List(kind)); }
            catch (Exception ex) { errors[kind] = ex.Message; }
        }

        Header("Profiles");
        foreach (var p in profiles)
        {
            var profile = p;
            if (hidden.Contains(Hidden.Key(p))) continue;
            var item = Item(p.Name, p.IsActive(connected), p.Keys);
            item.Click += delegate { ApplyProfile(profile); };
        }
        menu.Items.Add("Edit profiles...", null, delegate { EditProfiles(); });
        menu.Items.Add(new ToolStripSeparator());

        foreach (string kind in Device.Kinds)
        {
            var shown = connected.FindAll(d => d.Kind == kind && !hidden.Contains(Hidden.Key(d)));
            if (shown.Count == 0 && !errors.ContainsKey(kind)) continue; // whole section hidden
            Header(Device.Title(kind));
            foreach (var d in shown) Add(d);
            if (errors.ContainsKey(kind)) menu.Items.Add(new ToolStripMenuItem("Unavailable: " + errors[kind]) { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());
        }

        if (!hidden.Contains(Hidden.DeviceHotkeys)) menu.Items.Add("Device hotkeys...", null, delegate { EditHotkeys(); });
        if (!hidden.Contains(Hidden.Rename)) menu.Items.Add("Rename devices...", null, delegate { EditNames(); });
        bool startup = Startup.Enabled && Startup.Starts(Application.ExecutablePath);
        if (!hidden.Contains(Hidden.StartWithWindows)) Item("Start with Windows", startup, Keys.None).Click += delegate
        {
            try { Startup.Set(!startup); }
            catch (Exception ex) { icon.ShowBalloonTip(5000, "Couldn't change startup", ex.Message, ToolTipIcon.Error); }
        };
        bool keepSetup = SetupGuard.Enabled;
        if (!hidden.Contains(Hidden.KeepSetup)) Item(KeepSetupText, keepSetup, Keys.None).Click += delegate
        {
            try { SetupGuard.SetEnabled(!keepSetup); }
            catch (Exception ex) { icon.ShowBalloonTip(5000, "Couldn't change the setting", ex.Message, ToolTipIcon.Error); }
        };
        if (!hidden.Contains(Hidden.DesktopIcons)) menu.Items.Add(DesktopIconsMenu());
        menu.Items.Add(HideMenu(connected));
        menu.Items.Add("Check for updates...", null, delegate { CheckForUpdates(); });
        menu.Items.Add("Exit", null, delegate { icon.Visible = false; Application.Exit(); });

        var blank = new Bitmap(16 * dpi / 96, 16 * dpi / 96);
        SetImages(menu.Items, blank);
    }

    static void SetImages(ToolStripItemCollection items, Image image)
    {
        foreach (ToolStripItem i in items)
        {
            var item = i as ToolStripMenuItem;
            if (item == null) continue;
            item.ImageScaling = ToolStripItemImageScaling.None;
            item.Image = image;
            if (item.HasDropDownItems) SetImages(item.DropDownItems, image);
        }
    }

    const string KeepSetupText = "Ignore TVs and monitors turning on or off";

    ToolStripMenuItem DesktopIconsMenu()
    {
        var icons = new ToolStripMenuItem("Desktop icons");
        icons.DropDown.Font = menu.Font;
        icons.DropDown.Renderer = menu.Renderer;
        bool keep = IconKeeper.Enabled, grid = IconGrid.Enabled, same = IconKeeper.SameOnBoth;
        IconItem(icons, "Restore icons after switching", keep, delegate { IconKeeper.SetEnabled(!keep); });
        bool atStartup = IconKeeper.AtStartup;
        IconItem(icons, "Restore icons when Windows starts", atStartup, delegate { IconKeeper.AtStartup = !atStartup; }).Enabled = keep;
        IconItem(icons, "Tighter icon grid", grid, delegate { IconGrid.SetEnabled(!grid); });
        // Only works together with the other two.
        IconItem(icons, "Use one layout for all screens", same, delegate { IconKeeper.SameOnBoth = !same; }).Enabled = keep && grid;
        if (keep && grid)
        {
            icons.DropDownItems.Add(new ToolStripSeparator());
            foreach (string line in ScreenMatch.Report())
            {
                // Matching screens need nothing; otherwise a click opens the display settings in Windows.
                var item = IconItem(icons, line, false, delegate { System.Diagnostics.Process.Start("ms-settings:display"); });
                item.Enabled = line.StartsWith("Set ");
            }
        }
        return icons;
    }

    ToolStripMenuItem IconItem(ToolStripMenuItem parent, string text, bool isChecked, Action change)
    {
        var item = new ToolStripMenuItem(text.Replace("&", "&&")) { Checked = isChecked };
        item.Click += delegate
        {
            try { change(); }
            catch (Exception ex) { icon.ShowBalloonTip(5000, "Couldn't change the setting", ex.Message, ToolTipIcon.Error); }
        };
        parent.DropDownItems.Add(item);
        return item;
    }

    // Lists everything that can be hidden; a checkmark means hidden. Hotkeys and profiles still work for hidden items.
    ToolStripMenuItem HideMenu(List<Device> connected)
    {
        var hide = new ToolStripMenuItem("Hide");
        hide.DropDown.Font = menu.Font;
        hide.DropDown.Renderer = menu.Renderer;
        foreach (var p in profiles) HideItem(hide, p.Name, Hidden.Key(p));
        foreach (string kind in Device.Kinds)
        {
            if (hide.DropDownItems.Count > 0) hide.DropDownItems.Add(new ToolStripSeparator());
            foreach (var d in connected)
                if (d.Kind == kind) HideItem(hide, d.Name, Hidden.Key(d));
        }
        hide.DropDownItems.Add(new ToolStripSeparator());
        HideItem(hide, "Device hotkeys...", Hidden.DeviceHotkeys);
        HideItem(hide, "Rename devices...", Hidden.Rename);
        HideItem(hide, "Start with Windows", Hidden.StartWithWindows);
        HideItem(hide, KeepSetupText, Hidden.KeepSetup);
        HideItem(hide, "Desktop icons", Hidden.DesktopIcons);
        // Stay open so several items can be ticked in one go.
        hide.DropDown.Closing += delegate(object s, ToolStripDropDownClosingEventArgs e)
        {
            if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true;
        };
        return hide;
    }

    void HideItem(ToolStripMenuItem hide, string text, string key)
    {
        var item = new ToolStripMenuItem(text.Replace("&", "&&")) { Checked = hidden.Contains(key) };
        item.Click += delegate
        {
            if (!hidden.Remove(key)) hidden.Add(key);
            item.Checked = hidden.Contains(key);
            try { Hidden.Save(hidden); }
            catch (Exception ex) { icon.ShowBalloonTip(5000, "Couldn't save hidden items", ex.Message, ToolTipIcon.Error); }
        };
        hide.DropDownItems.Add(item);
    }

    void Header(string text)
    {
        menu.Items.Add(new ToolStripMenuItem(text) { Enabled = false, Font = new Font(menu.Font, FontStyle.Bold) });
    }

    ToolStripMenuItem Item(string text, bool isChecked, Keys hotkey)
    {
        var item = new ToolStripMenuItem(text.Replace("&", "&&")) { Checked = isChecked };
        if (hotkey != Keys.None) item.ShortcutKeyDisplayString = Hotkey.Describe(hotkey);
        menu.Items.Add(item);
        return item;
    }

    void Add(Device device)
    {
        var hotkey = hotkeys.Find(h => h.Kind == device.Kind && h.Id == device.Id);
        Item(device.Name, device.IsCurrent, hotkey == null ? Keys.None : hotkey.Keys).Click += delegate
        {
            soundTimer.Stop();
            if (device.IsCurrent) return;
            SetupGuard.OnOwnSwitch();
            try { device.Switch(); }
            catch (Exception ex) { ShowError(device.Name, ex.Message); }
        };
    }

    void ShowError(string name, string message)
    {
        icon.ShowBalloonTip(5000, "Couldn't fully switch to " + name, message, ToolTipIcon.Error);
    }

    // The program's own icon, in the size the taskbar uses on the primary display.
    void ShowIcon()
    {
        var handles = new IntPtr[1];
        int id, size = (int)(16 * Ui.DpiAt(new Point(10, 10)) / 96f);
        bool found = PrivateExtractIcons(Application.ExecutablePath, 0, size, size, handles, out id, 1, 0) == 1 && handles[0] != IntPtr.Zero;
        icon.Icon = found ? Icon.FromHandle(handles[0]) : SystemIcons.Application;
        if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
        iconHandle = handles[0];
    }

    IntPtr iconHandle;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint PrivateExtractIcons(string file, int index, int width, int height, IntPtr[] icons, out int id, uint count, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

    public void Dispose() { keys.Dispose(); icon.Dispose(); menu.Dispose(); }
}

// ---------------------------------------------------------------- Devices as shown in the menu

class Device
{
    public string Kind, Id, Name;
    public bool IsCurrent;
    public Action Switch;

    public static readonly string[] Kinds = { "display", "output", "input" };

    public static string Title(string kind)
    {
        return kind == "display" ? "Primary display" : kind == "output" ? "Sound output" : "Microphone";
    }

    public static List<Device> List(string kind)
    {
        var result = new List<Device>();
        if (kind == "display")
        {
            foreach (var d in Displays.List())
            {
                var target = d;
                result.Add(new Device { Kind = kind, Id = d.Id, Name = d.Name, IsCurrent = d.IsPrimary, Switch = delegate
                {
                    IconKeeper.BeforeSwitch();
                    int rc = Displays.MakePrimary(target, false);
                    IconKeeper.AfterSwitch();
                    if (rc != 0) throw new Win32Exception(rc);
                } });
            }
            return result;
        }
        Flow flow = kind == "output" ? Flow.Output : Flow.Input;
        foreach (var a in Audio.List(flow))
        {
            string id = a.Id;
            result.Add(new Device { Kind = kind, Id = id, Name = a.Name, IsCurrent = a.IsDefault,
                Switch = delegate { Audio.SetDefault(flow, id); } });
        }
        return result;
    }
}

// ---------------------------------------------------------------- Hotkeys

class Hotkey
{
    public Profile Profile; // set for a profile's hotkey; otherwise Kind and Id name a device
    public string Kind, Id, Name;
    public Keys Keys;

    // Kept next to the exe. One hotkey per line: key code, kind, device id, name (tab separated).
    static string FilePath { get { return Path.Combine(Store.Folder, "QuickSwitch.hotkeys.txt"); } }

    public static List<Hotkey> Load()
    {
        var result = new List<Hotkey>();
        if (!File.Exists(FilePath)) return result;
        foreach (string line in File.ReadAllLines(FilePath))
        {
            string[] f = line.Split('\t');
            int code;
            if (f.Length == 4 && int.TryParse(f[0], out code) && Array.IndexOf(Device.Kinds, f[1]) >= 0)
                result.Add(new Hotkey { Keys = (Keys)code, Kind = f[1], Id = f[2], Name = f[3] });
        }
        return result;
    }

    public static void Save(List<Hotkey> hotkeys)
    {
        File.WriteAllLines(FilePath, hotkeys.ConvertAll(
            h => (int)h.Keys + "\t" + h.Kind + "\t" + h.Id + "\t" + h.Name.Replace('\t', ' ')).ToArray());
    }

    public static string Describe(Keys keys)
    {
        if (keys == Keys.None) return "";
        Keys key = keys & Keys.KeyCode;
        string name = key.ToString();
        if (key >= Keys.D0 && key <= Keys.D9) name = name.Substring(1);
        else if (name.StartsWith("Oem"))
        {
            uint c = MapVirtualKey((uint)key, 2) & 0xFFFF;
            if (c != 0) name = ((char)c).ToString();
        }
        return ((keys & Keys.Control) != 0 ? "Ctrl+" : "") + ((keys & Keys.Alt) != 0 ? "Alt+" : "")
            + ((keys & Keys.Shift) != 0 ? "Shift+" : "") + name;
    }

    // Returns why a combination is a bad choice, or null if it is fine.
    public static string Problem(Keys keys)
    {
        Keys key = keys & Keys.KeyCode;
        if (key >= Keys.F13 && key <= Keys.F24) return null;
        if ((keys & (Keys.Control | Keys.Alt)) == 0) return "Include Ctrl or Alt.";
        if ((keys & Keys.Control) != 0 && (keys & Keys.Alt) != 0)
        {
            // Windows treats AltGr as Ctrl+Alt, so taking such a key would stop it typing @, $, { and so on.
            var state = new byte[256];
            state[0x11] = state[0x12] = 0x80;
            if ((keys & Keys.Shift) != 0) state[0x10] = 0x80;
            if (ToUnicode((uint)key, MapVirtualKey((uint)key, 0), state, new StringBuilder(8), 8, 4) != 0)
                return Describe(keys) + " is the same as an AltGr character on your keyboard.";
        }
        return null;
    }

    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ToUnicode(uint key, uint scan, byte[] state, StringBuilder buffer, int size, uint flags);
}

// Invisible window that receives the system-wide hotkey messages.
class HotkeyWindow : NativeWindow, IDisposable
{
    public event Action<Hotkey> Pressed;
    readonly Dictionary<int, Hotkey> active = new Dictionary<int, Hotkey>();

    // Sent to all windows when Explorer has restarted.
    static readonly int newTaskbar = App.RegisterWindowMessage("TaskbarCreated");

    public HotkeyWindow()
    {
        CreateHandle(new CreateParams());
        // Ask to be told when a screen is connected or disconnected. Windows stops that when the window closes.
        var filter = new ScreenFilter { Size = Marshal.SizeOf(typeof(ScreenFilter)), Type = 5, Kind = new Guid("E6F07B5F-EE97-4A90-B076-33F57BF4EAA7") };
        RegisterDeviceNotification(Handle, ref filter, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ScreenFilter { public int Size, Type, Reserved; public Guid Kind; public int Name; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr RegisterDeviceNotification(IntPtr window, ref ScreenFilter filter, int flags);

    // Replaces the active hotkeys. Returns a message naming any that another program already uses.
    public string Register(List<Hotkey> hotkeys)
    {
        Clear();
        string taken = null;
        for (int i = 0; i < hotkeys.Count; i++)
        {
            Keys k = hotkeys[i].Keys;
            uint mods = 0x4000; // don't repeat while held
            if ((k & Keys.Alt) != 0) mods |= 1;
            if ((k & Keys.Control) != 0) mods |= 2;
            if ((k & Keys.Shift) != 0) mods |= 4;
            if (RegisterHotKey(Handle, i + 1, mods, (uint)(k & Keys.KeyCode))) active[i + 1] = hotkeys[i];
            else taken = (taken == null ? "" : taken + ", ") + Hotkey.Describe(k);
        }
        return taken == null ? null : "Windows or another program already uses: " + taken;
    }

    public void Clear()
    {
        foreach (int id in active.Keys) UnregisterHotKey(Handle, id);
        active.Clear();
    }

    protected override void WndProc(ref Message m)
    {
        Hotkey hotkey;
        if (m.Msg == App.CloseMessage) Application.Exit();
        if (m.Msg == 0x219) // a device was connected or disconnected
        {
            int what = (int)m.WParam;
            if ((what == 0x8000 || what == 0x8004) && m.LParam != IntPtr.Zero && Marshal.ReadInt32(m.LParam, 4) == 5) SetupGuard.OnScreenNews(); // a screen
            else SetupGuard.OnDevicesChanged();
        }
        if (m.Msg == newTaskbar) IconGrid.OnNewDesktop();
        if (m.Msg == 0x312 && active.TryGetValue((int)m.WParam, out hotkey) && Pressed != null) Pressed(hotkey);
        base.WndProc(ref m);
    }

    public void Dispose() { Clear(); DestroyHandle(); }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
}

// Text box that records the key combination pressed in it.
class HotkeyBox : TextBox
{
    public Hotkey Target;
    public Action<string> Report;

    public HotkeyBox() { ReadOnly = true; BackColor = SystemColors.Window; ShortcutsEnabled = false; }

    public void Set(Keys keys) { Target.Keys = keys; Text = Hotkey.Describe(keys); }

    protected override bool ProcessCmdKey(ref Message m, Keys keys)
    {
        Keys key = keys & Keys.KeyCode;
        if (key == Keys.ControlKey || key == Keys.ShiftKey || key == Keys.Menu) return true;
        if ((keys & (Keys.Control | Keys.Alt)) == 0 && (key == Keys.Tab || key == Keys.Enter || key == Keys.Escape))
            return base.ProcessCmdKey(ref m, keys);
        if (keys == Keys.Delete || keys == Keys.Back) { Set(Keys.None); Report(""); return true; }
        string problem = Hotkey.Problem(keys);
        if (problem == null) Set(keys);
        Report(problem ?? "");
        return true;
    }
}

class HotkeyForm : ScaledForm
{
    readonly List<HotkeyBox> boxes = new List<HotkeyBox>();
    readonly Label status = new Label { AutoSize = true, ForeColor = Color.Firebrick, Margin = new Padding(3, 8, 3, 8) };
    readonly TableLayoutPanel table = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, Padding = new Padding(12) };

    public HotkeyForm(List<Hotkey> current, Func<List<Hotkey>, string> trySave)
    {
        Text = "QuickSwitch device hotkeys";
        Controls.Add(table);

        Wide(new Label { AutoSize = true, Margin = new Padding(3, 0, 3, 4), Text = "Click a box and press the keys you want, for example Ctrl+Shift+F1." });
        foreach (string kind in Device.Kinds)
        {
            var devices = new List<Device>();
            try { devices = Device.List(kind); } catch (Exception) { } // saved hotkeys are still listed below
            Wide(new Label { AutoSize = true, Margin = new Padding(3, 10, 3, 2), Text = Device.Title(kind), Font = new Font(Font, FontStyle.Bold) });
            foreach (var d in devices)
            {
                var saved = current.Find(h => h.Kind == kind && h.Id == d.Id);
                Row(d.Name, new Hotkey { Kind = kind, Id = d.Id, Name = d.Name, Keys = saved == null ? Keys.None : saved.Keys });
            }
            foreach (var h in current)
                if (h.Kind == kind && !devices.Exists(d => d.Id == h.Id))
                    Row(h.Name + " (not connected)", new Hotkey { Kind = kind, Id = h.Id, Name = h.Name, Keys = h.Keys });
        }
        Wide(status);

        var save = new FitButton { Text = "Save", AutoSize = true };
        var cancel = new FitButton { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Right };
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        Wide(buttons);
        AcceptButton = save;
        CancelButton = cancel;
        save.Click += delegate
        {
            var chosen = new List<Hotkey>();
            foreach (var box in boxes) if (box.Target.Keys != Keys.None) chosen.Add(box.Target);
            string error = trySave(chosen);
            if (error == null) DialogResult = DialogResult.OK;
            else status.Text = error;
        };
        Shown += delegate { Activate(); };
    }

    void Wide(Control c) { table.Controls.Add(c); table.SetColumnSpan(c, 3); }

    void Row(string name, Hotkey hotkey)
    {
        var box = new HotkeyBox { Target = hotkey, Width = Font.Height * 11, Report = s => status.Text = s };
        box.Set(hotkey.Keys);
        var clear = new FitButton { Text = "Clear", AutoSize = true, TabStop = false };
        clear.Click += delegate { box.Set(Keys.None); };
        table.Controls.Add(new Label { Text = name, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left });
        table.Controls.Add(box);
        table.Controls.Add(clear);
        boxes.Add(box);
    }
}

// ---------------------------------------------------------------- Scaling

// Each screen can have its own scaling, and this version of Windows Forms only follows one of them,
// so text and window sizes are worked out here for the screen being used.
static class Ui
{
    public static Func<Point> Anchor = () => Cursor.Position; // menus and windows open on this point's screen

    public static void EnablePerScreenScaling()
    {
        if (!SetProcessDpiAwarenessContext((IntPtr)(-4))) SetProcessDPIAware();
    }

    public static int DpiAt(Point point)
    {
        uint x, y;
        return GetDpiForMonitor(MonitorFromPoint(point, 2), 0, out x, out y) == 0 ? (int)x : 96;
    }

    // Asks Windows directly: Windows Forms remembers old screen positions for a moment after screens change.
    public static Rectangle WorkingArea(Point point)
    {
        var info = new MonitorInfo { Size = 40 };
        if (!GetMonitorInfo(MonitorFromPoint(point, 2), ref info)) return Screen.FromPoint(point).WorkingArea;
        return Rectangle.FromLTRB(info.WorkLeft, info.WorkTop, info.WorkRight, info.WorkBottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags; }

    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    // Sized in pixels, because point sizes are always converted using the main scaling.
    public static Font FontFor(int dpi, FontStyle style)
    {
        var font = SystemFonts.MessageBoxFont;
        return new Font(font.FontFamily, 12f * dpi / 96, style, GraphicsUnit.Pixel);
    }

    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point point, int flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
}

// Button that always fits its text, also after scaling down.
class FitButton : Button
{
    public FitButton() { AutoSizeMode = AutoSizeMode.GrowAndShrink; Padding = new Padding(8, 1, 8, 1); }
}

// Draws checkmarks and submenu arrows at the size of the menu text; the built-in ones have a fixed size.
// Every item has a blank image, which makes the menu reserve enough room for the checkmark.
class MenuRenderer : ToolStripProfessionalRenderer
{
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) { }

    // Checked items arrive here because they have an image.
    protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
    {
        var item = e.Item as ToolStripMenuItem;
        if (item == null || !item.Checked) return;
        var r = e.ImageRectangle;
        float u = r.Width / 16f;
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var pen = new Pen(Color.FromArgb(0, 120, 215), 2 * u))
            e.Graphics.DrawLines(pen, new[] { new PointF(r.X + 3 * u, r.Y + 8 * u), new PointF(r.X + 6.5f * u, r.Y + 11.5f * u), new PointF(r.X + 13 * u, r.Y + 4.5f * u) });
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        float u = e.Item.Font.Height / 16f, right = e.ArrowRectangle.Right - 2 * u, y = e.ArrowRectangle.Y + e.ArrowRectangle.Height / 2f;
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var brush = new SolidBrush(e.ArrowColor))
            e.Graphics.FillPolygon(brush, new[] { new PointF(right - 4 * u, y - 4 * u), new PointF(right, y), new PointF(right - 4 * u, y + 4 * u) });
    }
}

// A settings window that is laid out at 96 dpi, then scaled to its screen when shown or moved.
class ScaledForm : Form
{
    int dpi = 96;

    public ScaledForm()
    {
        AutoScaleMode = AutoScaleMode.None;
        Font = Ui.FontFor(96, FontStyle.Regular);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.Manual;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
    }

    protected virtual Point OpenAt { get { return Ui.Anchor(); } } // opens on this point's screen

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Ui.WorkingArea(OpenAt);
        Location = new Point(area.X + area.Width / 2, area.Y + area.Height / 2); // move to the right screen first
        Rescale(Ui.DpiAt(Location));
        Location = new Point(area.X + Math.Max(0, (area.Width - Width) / 2), area.Y + Math.Max(0, (area.Height - Height) / 2));
    }

    void Rescale(int newDpi)
    {
        if (newDpi == dpi) return;
        float ratio = (float)newDpi / dpi;
        dpi = newDpi;
        SuspendLayout();
        Font = Ui.FontFor(dpi, FontStyle.Regular);
        foreach (Control c in Controls) { SetFonts(c); c.Scale(new SizeF(ratio, ratio)); }
        ResumeLayout(true);
    }

    void SetFonts(Control c)
    {
        if (c.Font.Bold) c.Font = Ui.FontFor(dpi, FontStyle.Bold);
        var box = c as ComboBox;
        if (box != null)
            foreach (var item in box.Items)
                box.DropDownWidth = Math.Max(box.DropDownWidth, TextRenderer.MeasureText(item.ToString(), Font).Width + 8);
        foreach (Control child in c.Controls) SetFonts(child);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x2E0 && Visible) Rescale((int)m.WParam & 0xFFFF); // moved to a screen with other scaling
    }
}

// ---------------------------------------------------------------- Screen editor

// Draws the screens to scale. Click one to select it, drag it to move it.
class ScreenMap : Control
{
    public List<ScreenConfig> Screens;
    public string PrimaryId;
    public ScreenConfig Selected;
    public event Action Changed;

    Point grabbed;
    Rectangle before;
    bool dragging;
    float zoom;
    PointF offset;

    public ScreenMap() { DoubleBuffered = true; ResizeRedraw = true; BackColor = Color.FromArgb(32, 32, 32); }

    // Screens that are on fill the upper part; the ones that are off wait in a row below.
    void Measure()
    {
        var all = Rectangle.Empty;
        foreach (var s in Screens) if (s.On) all = all.IsEmpty ? s.Bounds : Rectangle.Union(all, s.Bounds);
        float room = Screens.Exists(s => !s.On) ? Height * 0.72f : Height;
        zoom = Math.Min(Width * 0.92f / Math.Max(1, all.Width), room * 0.88f / Math.Max(1, all.Height));
        offset = new PointF((Width - all.Width * zoom) / 2 - all.X * zoom, (room - all.Height * zoom) / 2 - all.Y * zoom);
    }

    RectangleF Box(ScreenConfig s)
    {
        if (s.On) return new RectangleF(offset.X + s.Bounds.X * zoom, offset.Y + s.Bounds.Y * zoom, s.Bounds.Width * zoom, s.Bounds.Height * zoom);
        var off = Screens.FindAll(x => !x.On);
        float h = Height * 0.19f, w = h * 1.7f, gap = h * 0.25f, left = (Width - off.Count * (w + gap) + gap) / 2;
        return new RectangleF(left + off.IndexOf(s) * (w + gap), Height * 0.77f, w, h);
    }

    // "Monitor  (Display 1)" shows as 1, like in Windows settings.
    static string Number(ScreenConfig s)
    {
        int i = s.Name.LastIndexOf("(Display ");
        return i < 0 ? "?" : s.Name.Substring(i + 9).TrimEnd(')');
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Screens == null) return;
        if (!dragging) Measure();
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            foreach (var s in Screens)
            {
                var r = RectangleF.Inflate(Box(s), -1.5f, -1.5f);
                var fill = s == Selected ? Color.FromArgb(0, 120, 215) : s.On ? Color.FromArgb(70, 70, 70) : Color.FromArgb(42, 42, 42);
                using (var brush = new SolidBrush(fill)) g.FillRectangle(brush, r);
                using (var pen = new Pen(s.Id == PrimaryId ? Color.White : Color.FromArgb(110, 110, 110), s.Id == PrimaryId ? 2 : 1))
                {
                    if (!s.On) pen.DashStyle = System.Drawing.Drawing2D.DashStyle.Dash;
                    g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
                }
                string text = Number(s) + (s.On ? "" : " off");
                float size = Math.Max(Font.Size * 0.9f, Math.Min(r.Height * 0.3f, Font.Size * 2));
                using (var font = new Font(Font.FontFamily, size, FontStyle.Regular, GraphicsUnit.Pixel))
                    g.DrawString(text, font, s.On || s == Selected ? Brushes.White : Brushes.Gray, r, center);
            }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        var hit = Screens.FindLast(s => Box(s).Contains(e.Location));
        if (hit == null) return;
        Selected = hit;
        if (hit.On && e.Button == MouseButtons.Left) { dragging = true; grabbed = e.Location; before = hit.Bounds; }
        Notify();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging) return;
        Selected.Bounds.Location = new Point(before.X + (int)((e.X - grabbed.X) / zoom), before.Y + (int)((e.Y - grabbed.Y) / zoom));
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!dragging) return;
        dragging = false;
        var others = Screens.FindAll(s => s.On && s != Selected);
        if (Math.Abs(e.X - grabbed.X) + Math.Abs(e.Y - grabbed.Y) < 4 || others.Count == 0) Selected.Bounds = before;
        else
        {
            Selected.Bounds = Arrange.Attach(Selected.Bounds, others.ConvertAll(s => s.Bounds));
            Arrange.Tidy(Screens.FindAll(s => s.On), PrimaryId);
        }
        Notify();
    }

    public void Notify() { Invalidate(); if (Changed != null) Changed(); }
}

class ScreenForm : ScaledForm
{
    readonly ScreenMap map = new ScreenMap { Size = new Size(640, 270), Margin = new Padding(3, 3, 3, 10) };
    readonly Label title = new Label { AutoSize = true };
    readonly CheckBox on = new CheckBox { Text = "Use this screen", AutoSize = true };
    readonly CheckBox primary = new CheckBox { Text = "Primary display", AutoSize = true, Margin = new Padding(20, 3, 3, 3) };
    readonly ComboBox rate = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 90 };
    readonly Label status = new Label { AutoSize = true, ForeColor = Color.Firebrick, Margin = new Padding(3, 8, 3, 8) };
    bool filling;

    public ScreenSetup Setup { get { return new ScreenSetup { Screens = map.Screens }; } }
    public ScreenConfig Primary { get { return map.Screens.Find(s => s.Id == map.PrimaryId); } }

    public ScreenForm(string profileName, ScreenSetup setup, string primaryId)
    {
        Text = "Screens for " + profileName;
        Load_(setup, primaryId);
        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Padding = new Padding(12) };
        Controls.Add(layout);
        layout.Controls.Add(new Label { AutoSize = true, Margin = new Padding(3, 0, 3, 8), Text = "Drag the screens to match how they stand. Click one to change it. The primary display has a white border." });
        layout.Controls.Add(map);
        title.Font = new Font(Font, FontStyle.Bold);
        layout.Controls.Add(title);

        var options = Line();
        options.Controls.Add(on);
        options.Controls.Add(primary);
        options.Controls.Add(new Label { Text = "Refresh rate", AutoSize = true, Margin = new Padding(20, 5, 3, 3) });
        options.Controls.Add(rate);
        layout.Controls.Add(options);
        layout.Controls.Add(status);

        var current = new FitButton { Text = "Copy current screens", AutoSize = true };
        var test = new FitButton { Text = "Try it for 10 seconds", AutoSize = true };
        var ok = new FitButton { Text = "OK", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new FitButton { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = Line();
        buttons.Anchor = AnchorStyles.Right;
        foreach (var b in new[] { current, test, ok, cancel }) buttons.Controls.Add(b);
        layout.Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;

        map.Changed += ShowSelected;
        on.Click += delegate { SetOn(); };
        primary.Click += delegate { map.PrimaryId = map.Selected.Id; map.Notify(); };
        rate.SelectedIndexChanged += delegate { if (!filling) map.Selected.SetRate((int)rate.SelectedItem); };
        current.Click += delegate
        {
            var now = ScreenSetup.FromCurrent();
            var off = map.Screens.FindAll(s => !now.Screens.Exists(n => n.Id == s.Id));
            foreach (var s in off) { s.On = false; now.Screens.Add(s); }
            Load_(now, Displays.List().Find(d => d.IsPrimary).Id);
            map.Notify();
        };
        test.Click += delegate { TryIt(); };
        ShowSelected();
    }

    static FlowLayoutPanel Line() { return new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) }; }

    void Load_(ScreenSetup setup, string primaryId)
    {
        map.Screens = setup.Screens;
        var first = map.Screens.Find(s => s.Id == primaryId && s.On) ?? map.Screens.Find(s => s.On);
        map.PrimaryId = first == null ? "" : first.Id;
        map.Selected = first ?? map.Screens[0];
    }

    void SetOn()
    {
        var s = map.Selected;
        s.On = on.Checked;
        Arrange.Tidy(map.Screens.FindAll(x => x.On), map.PrimaryId); // close the gap, or find a free spot
        map.Notify();
    }

    void ShowSelected()
    {
        var s = map.Selected;
        filling = true;
        title.Text = s.Name + "   " + s.Bounds.Width + " x " + s.Bounds.Height;
        bool isPrimary = s.Id == map.PrimaryId;
        on.Checked = s.On;
        on.Enabled = !isPrimary; // choose another primary display before turning this one off
        primary.Checked = isPrimary;
        primary.Enabled = s.On && !isPrimary;
        int now = (int)Math.Round(s.Hz);
        rate.Items.Clear();
        var rates = new SortedSet<int>(s.Rates);
        rates.Add(now);
        foreach (int hz in rates) rate.Items.Add(hz);
        rate.SelectedItem = now;
        rate.FormatString = "0 'Hz'";
        rate.FormattingEnabled = true;
        rate.Enabled = s.On;
        filling = false;
    }

    // Shows the setup for real, then always goes back, so a setting that gives a black screen can't get stuck.
    void TryIt()
    {
        status.Text = "";
        var back = ScreenSetup.FromCurrent();
        string backPrimary = Displays.List().Find(d => d.IsPrimary).Id;
        var sound = CurrentSound();
        SetupGuard.Stop(); // it must not end the test
        IconKeeper.BeforeSwitch();
        try
        {
            int rc = Displays.ApplyScreens(map.Screens, map.PrimaryId, false);
            if (rc != 0) { status.Text = "Windows didn't accept this setup: " + new Win32Exception(rc).Message; return; }
            using (var wait = new CountdownForm(10)) wait.ShowDialog();
        }
        finally
        {
            back.TurnOffOthers();
            back.Apply(backPrimary);
            IconKeeper.AfterSwitch();
            KeepSound(sound);
            SetupGuard.Start();
            SetupGuard.OnOwnSwitch();
        }
    }

    static Profile CurrentSound()
    {
        var p = new Profile();
        for (int i = 1; i < Device.Kinds.Length; i++)
            try
            {
                var device = Device.List(Device.Kinds[i]).Find(d => d.IsCurrent);
                if (device != null) p.Ids[i] = device.Id;
            }
            catch (Exception) { }
        return p;
    }

    // Turning a screen off removes its sound device, so select the earlier sound again while the devices come back.
    static void KeepSound(Profile sound)
    {
        int ticks = 0;
        var timer = new System.Windows.Forms.Timer { Interval = 500 };
        timer.Tick += delegate
        {
            try { sound.SettleSound(); } catch (Exception) { }
            if (++ticks >= 16) timer.Dispose();
        };
        timer.Start();
    }
}

class CountdownForm : ScaledForm
{
    protected override Point OpenAt { get { return new Point(10, 10); } } // always on the primary display

    // Esc works even if another window is in front.
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); RegisterHotKey(Handle, 1, 0, (uint)Keys.Escape); }
    protected override void OnHandleDestroyed(EventArgs e) { UnregisterHotKey(Handle, 1); base.OnHandleDestroyed(e); }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312) DialogResult = DialogResult.Cancel;
        base.WndProc(ref m);
    }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);

    public CountdownForm(int seconds)
    {
        Text = "Trying the screens";
        ControlBox = false;
        TopMost = true;
        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Padding = new Padding(16) };
        var text = new Label { AutoSize = true, Margin = new Padding(3, 3, 3, 12) };
        var stop = new FitButton { Text = "Cancel test (Esc)", AutoSize = true, DialogResult = DialogResult.OK };
        layout.Controls.Add(text);
        layout.Controls.Add(stop);
        Controls.Add(layout);
        AcceptButton = CancelButton = stop;
        var timer = new System.Windows.Forms.Timer { Interval = 1000 };
        Action show = () => text.Text = "Going back to the previous screens in " + seconds + " seconds.";
        show();
        timer.Tick += delegate { seconds--; show(); if (seconds <= 0) DialogResult = DialogResult.OK; };
        Shown += delegate { timer.Start(); Activate(); };
        FormClosed += delegate { timer.Dispose(); };
    }
}

// ---------------------------------------------------------------- Names

// Names the user gave to screens and sound devices.
static class Names
{
    static Dictionary<string, string> custom;
    static readonly Dictionary<string, string> originals = new Dictionary<string, string>();

    static string Key(string kind, string id) { return kind + "\t" + id; }

    // The user's name for a device, or the one Windows gives it.
    public static string For(string kind, string id, string original)
    {
        originals[Key(kind, id)] = original;
        return Custom(kind, id) ?? original;
    }

    public static string Custom(string kind, string id)
    {
        if (custom == null) custom = Load();
        string name;
        return custom.TryGetValue(Key(kind, id), out name) ? name : null;
    }

    public static string Original(string kind, string id)
    {
        string name;
        return originals.TryGetValue(Key(kind, id), out name) ? name : null;
    }

    // Updates a name saved earlier, for example in a profile. Screens keep their "(Display 1)" ending.
    public static string Update(string kind, string id, string saved)
    {
        string name = Custom(kind, id) ?? Original(kind, id);
        if (name == null) return saved;
        int number = kind == "display" ? saved.LastIndexOf("  (Display ") : -1;
        return number < 0 ? name : name + saved.Substring(number);
    }

    public static void Update(List<Profile> profiles, List<Hotkey> hotkeys)
    {
        foreach (var p in profiles)
        {
            for (int i = 0; i < p.Ids.Length; i++)
                if (p.Ids[i] != "") p.DeviceNames[i] = Update(Device.Kinds[i], p.Ids[i], p.DeviceNames[i]);
            if (p.Screens != null)
                foreach (var s in p.Screens.Screens) s.Name = Update("display", s.Id, s.Name);
        }
        foreach (var h in hotkeys) h.Name = Update(h.Kind, h.Id, h.Name);
    }

    // Kept next to the exe. One name per line: kind, device id, name (tab separated).
    static string FilePath { get { return Path.Combine(Store.Folder, "QuickSwitch.names.txt"); } }

    static Dictionary<string, string> Load()
    {
        var result = new Dictionary<string, string>();
        if (File.Exists(FilePath))
            foreach (string line in File.ReadAllLines(FilePath))
            {
                string[] f = line.Split('\t');
                if (f.Length == 3) result[Key(f[0], f[1])] = f[2];
            }
        return result;
    }

    // An empty name goes back to the original.
    public static void Save(Dictionary<Device, string> names)
    {
        var updated = new Dictionary<string, string>(custom ?? Load());
        foreach (var n in names)
        {
            string name = n.Value.Replace('\t', ' ').Replace('|', ' ').Replace(';', ' ').Trim(); // these separate saved values
            if (name == "" || name == Original(n.Key.Kind, n.Key.Id)) updated.Remove(Key(n.Key.Kind, n.Key.Id));
            else updated[Key(n.Key.Kind, n.Key.Id)] = name;
        }
        var lines = new List<string>();
        foreach (var n in updated) lines.Add(n.Key + "\t" + n.Value);
        File.WriteAllLines(FilePath, lines.ToArray());
        custom = updated;
    }
}

class RenameForm : ScaledForm
{
    readonly Dictionary<Device, TextBox> boxes = new Dictionary<Device, TextBox>();

    public RenameForm(List<Profile> profiles)
    {
        Text = "QuickSwitch names";
        var table = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Padding = new Padding(12) };
        Controls.Add(table);
        Action<Control> wide = c => { table.Controls.Add(c); table.SetColumnSpan(c, 2); };
        wide(new Label { AutoSize = true, Margin = new Padding(3, 0, 3, 4), Text = "Type your own names. Leave a box empty to use the original name." });
        foreach (string kind in Device.Kinds)
        {
            var devices = new List<Device>();
            try { devices = Device.List(kind); } catch (Exception) { }
            if (kind == "display") // include screens that are off but used in a profile
                foreach (var p in profiles)
                    if (p.Screens != null)
                        foreach (var s in p.Screens.Screens)
                            if (!devices.Exists(d => d.Id == s.Id)) devices.Add(new Device { Kind = kind, Id = s.Id, Name = s.Name });
            wide(new Label { AutoSize = true, Margin = new Padding(3, 10, 3, 2), Text = kind == "display" ? "Screens" : Device.Title(kind), Font = new Font(Font, FontStyle.Bold) });
            foreach (var d in devices)
            {
                string original = Names.Original(kind, d.Id) ?? d.Name;
                int number = kind == "display" ? d.Name.LastIndexOf("  (Display ") : -1;
                if (number >= 0 && !original.EndsWith(d.Name.Substring(number))) original += d.Name.Substring(number);
                table.Controls.Add(new Label { Text = original, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left });
                var box = new TextBox { Text = Names.Custom(kind, d.Id) ?? "", Width = Font.Height * 15, MaxLength = 60 };
                table.Controls.Add(box);
                boxes[d] = box;
            }
        }
        var status = new Label { AutoSize = true, ForeColor = Color.Firebrick, Margin = new Padding(3, 8, 3, 8) };
        wide(status);
        var save = new FitButton { Text = "Save", AutoSize = true };
        var cancel = new FitButton { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Right };
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        wide(buttons);
        AcceptButton = save;
        CancelButton = cancel;
        save.Click += delegate
        {
            var names = new Dictionary<Device, string>();
            foreach (var b in boxes) names[b.Key] = b.Value.Text;
            try { Names.Save(names); DialogResult = DialogResult.OK; }
            catch (Exception ex) { status.Text = "Couldn't save: " + ex.Message; }
        };
        Shown += delegate { Activate(); };
    }
}

// ---------------------------------------------------------------- Hidden menu items

static class Hidden
{
    public const string DeviceHotkeys = "command\tdevice hotkeys", StartWithWindows = "command\tstart with windows",
        Rename = "command\trename devices", DesktopIcons = "command\tdesktop icons",
        KeepSetup = "command\tkeep setup";

    public static string Key(Device d) { return d.Kind + "\t" + d.Id; }
    public static string Key(Profile p) { return "profile\t" + p.Name; }

    // Kept next to the exe, one key per line.
    static string FilePath { get { return Path.Combine(Store.Folder, "QuickSwitch.hidden.txt"); } }

    public static HashSet<string> Load()
    {
        return new HashSet<string>(File.Exists(FilePath) ? File.ReadAllLines(FilePath) : new string[0]);
    }

    public static void Save(HashSet<string> hidden) { File.WriteAllLines(FilePath, hidden); }
}

// ---------------------------------------------------------------- Keep the setup when a screen turns on

// Windows can change the default sound device and the screens when a TV or monitor is turned on or off. This puts back
// what was in use before. Changes made in QuickSwitch or Windows at other times are left alone. Works from events only.
static class SetupGuard
{
    const int Quiet = 30000; // a TV can connect several times while it starts, so it is over after this long without news
    const int Near = 3000; // a sound change this close to a sound device coming or going was made by Windows
    const int Slow = 12000; // Windows can need this long to change the screens after one is connected
    const int MostTries = 10, MostScreenTries = 3; // for each time a screen turns on, so that this never fights with another program

    static string SettingPath { get { return Path.Combine(Store.Folder, "QuickSwitch.keepsetup.txt"); } }

    public static bool Enabled
    {
        get
        {
            try { return File.Exists(SettingPath) && File.ReadAllText(SettingPath).Trim() == "on"; }
            catch (Exception) { return false; }
        }
    }

    public static void SetEnabled(bool on)
    {
        File.WriteAllText(SettingPath, on ? "on" : "off");
        if (on) { Start(); return; }
        Stop();
        SoundLock.Forget();
    }

    static readonly System.Windows.Forms.Timer timer = CreateTimer();
    static SynchronizationContext ui;
    static Listener listener;
    static IMMDeviceEnumerator devices; // kept so that Windows keeps reporting to the listener

    // What to keep: the sound devices for normal sound and calls, and the screens.
    static readonly string[] sound = new string[4];
    static ScreenSetup screens;
    static string primary;
    static HashSet<string> connected;

    // Times in Environment.TickCount; 0 means not now.
    static int soundNews, screenNews, ownSwitch, soundChanged, screensChanged;
    static int tries, screenTries;

    static System.Windows.Forms.Timer CreateTimer()
    {
        var t = new System.Windows.Forms.Timer();
        t.Tick += delegate { Check(); };
        return t;
    }

    public static void Start()
    {
        if (!Enabled || listener != null) return;
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        listener = new Listener();
        devices = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        Marshal.ThrowExceptionForHR(devices.RegisterEndpointNotificationCallback(listener));
        SystemEvents.DisplaySettingsChanged += OnScreensChanged;
        soundNews = screenNews = ownSwitch = soundChanged = screensChanged = 0;
        try { connected = Displays.ConnectedIds(); }
        catch (Exception) { connected = new HashSet<string>(); }
        RememberSound();
        RememberScreens();
    }

    public static void Stop()
    {
        if (listener == null) return;
        timer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnScreensChanged;
        devices.UnregisterEndpointNotificationCallback(listener);
        listener = null;
        devices = null;
    }

    static int Now { get { int now = Environment.TickCount; return now == 0 ? 1 : now; } }
    static bool Within(int since, int milliseconds) { return since != 0 && Environment.TickCount - since < milliseconds; }

    // The user switches something here: take over the result once it has settled.
    public static void OnOwnSwitch()
    {
        if (listener == null) return;
        ownSwitch = Now;
        soundNews = screenNews = soundChanged = screensChanged = 0;
        Plan(1000);
    }

    // Something was connected or disconnected. Only screens matter, not for example a USB headset.
    public static void OnDevicesChanged()
    {
        if (listener == null) return;
        try
        {
            var now = Displays.ConnectedIds();
            if (now.SetEquals(connected)) return;
            connected = now;
            OnScreenNews();
        }
        catch (Win32Exception) { } // changing right now; more news follows
    }

    public static void OnScreenNews()
    {
        if (listener == null || Within(ownSwitch, 10000)) return;
        if (!Within(screenNews, Quiet) && !Within(soundNews, Quiet)) tries = screenTries = 0;
        screenNews = Now;
        Plan(300);
    }

    // The sound output of a TV or monitor came or went.
    public static void OnSoundNews()
    {
        if (listener == null || Within(ownSwitch, 10000)) return;
        if (!Within(screenNews, Quiet) && !Within(soundNews, Quiet)) tries = screenTries = 0;
        soundNews = Now;
        LockSound();
        Plan(300);
    }

    public static void OnSoundChanged()
    {
        if (listener == null) return;
        soundChanged = Now;
        Plan(300);
    }

    static void OnScreensChanged(object sender, EventArgs e)
    {
        OnDevicesChanged();
        if (listener == null) return;
        screensChanged = Now;
        Plan(300);
    }

    static void Plan(int milliseconds)
    {
        timer.Stop();
        timer.Interval = milliseconds;
        timer.Start();
    }

    static void Check()
    {
        timer.Stop();
        try
        {
            if (Within(ownSwitch, 10000)) { Plan(2000); return; }
            if (ownSwitch != 0) { ownSwitch = soundNews = screenNews = soundChanged = screensChanged = 0; RememberSound(); RememberScreens(); return; }
            CheckScreens();
            CheckSound();
        }
        catch (Exception) { } // devices can vanish while being read; more news follows
        if (soundNews != 0 || screenNews != 0 || soundChanged != 0 || screensChanged != 0) Plan(1000);
    }

    static void CheckSound()
    {
        if (soundNews == 0)
        {
            // Without news about a screen, the change was made on purpose. Wait first: the news can come after the change.
            if (soundChanged != 0 && !Within(soundChanged, Near)) { soundChanged = 0; RememberSound(); }
            return;
        }
        bool over = !Within(soundNews, Quiet);
        // Long after the last news, it is the user who picks another device.
        bool byUser = soundChanged != 0 && soundChanged - soundNews > Near;
        if (byUser || over) { if (over) soundNews = 0; soundChanged = 0; RememberSound(); return; }
        for (int i = 0; i < sound.Length; i++)
        {
            var flow = i < 2 ? Flow.Output : Flow.Input;
            string now = Audio.DefaultId(flow, i % 2 + 1);
            if (sound[i] == null || now == sound[i] || !Audio.IsActive(sound[i]) || tries >= MostTries) continue;
            tries++;
            if (i % 2 == 0) Audio.SetRole(sound[i], 0);
            Audio.SetRole(sound[i], i % 2 + 1);
            soundChanged = 0;
        }
        if (soundChanged != 0 && !Within(soundChanged, Near)) soundChanged = 0;
    }

    static void CheckScreens()
    {
        if (screenNews == 0)
        {
            if (screensChanged != 0 && !Within(screensChanged, Near)) { screensChanged = 0; RememberScreens(); }
            return;
        }
        bool over = !Within(screenNews, Quiet);
        bool byUser = screensChanged != 0 && screensChanged - screenNews > Slow;
        if (byUser || over) { if (over) screenNews = 0; screensChanged = 0; RememberScreens(); return; }
        if (screens == null) return;
        screens.TurnOffOthers();
        if (screens.IsActive(primary) || screenTries >= MostScreenTries) return;
        if (!screens.Screens.TrueForAll(s => !s.On || connected.Contains(s.Id))) return; // one of them is gone; it may come back
        screenTries++;
        IconKeeper.BeforeSwitch();
        screens.Apply(primary);
        IconKeeper.AfterSwitch();
        screensChanged = 0;
        screenNews = Now; // the change itself can make screens reconnect
    }

    static void RememberSound()
    {
        for (int i = 0; i < sound.Length; i++)
            try { sound[i] = Audio.DefaultId(i < 2 ? Flow.Output : Flow.Input, i % 2 + 1); }
            catch (Exception) { sound[i] = null; }
        LockSound();
    }

    static void LockSound()
    {
        try { SoundLock.Lock(sound[0], sound[1]); }
        catch (Exception) { } // without it the sound is still put back afterwards
    }

    static void RememberScreens()
    {
        try
        {
            var now = Displays.List().Find(d => d.IsPrimary);
            if (now == null) return;
            screens = ScreenSetup.FromCurrent();
            primary = now.Id;
        }
        catch (Exception) { screens = null; }
    }

    // Called by Windows on another thread.
    [ComVisible(true)]
    class Listener : IMMNotificationClient
    {
        int News(string id)
        {
            ui.Post(delegate { try { if (Audio.IsOnScreen(id)) OnSoundNews(); } catch (Exception) { } }, null);
            return 0;
        }

        public int OnDeviceStateChanged(string id, int state) { return state == 2 ? 0 : News(id); } // 2: disabled, so Windows won't use it
        public int OnDeviceAdded(string id) { return News(id); }
        public int OnDeviceRemoved(string id) { return 0; }
        public int OnDefaultDeviceChanged(int flow, int role, string id) { ui.Post(delegate { OnSoundChanged(); }, null); return 0; }
        public int OnPropertyValueChanged(string id, PropertyKey key) { return 0; }
    }
}

// Disables the sound outputs of TVs and monitors that aren't in use, so that Windows can't switch to them when their
// screen turns on. They stay in QuickSwitch's menu and are enabled when chosen there. Part of SetupGuard.
static class SoundLock
{
    static string FilePath { get { return Path.Combine(Store.Folder, "QuickSwitch.soundlock.txt"); } }

    static HashSet<string> known = new HashSet<string>(); // every output this has disabled, also in earlier runs
    static readonly HashSet<string> locked = new HashSet<string>();

    static HashSet<string> Load()
    {
        try { return new HashSet<string>(File.Exists(FilePath) ? File.ReadAllLines(FilePath) : new string[0]); }
        catch (Exception) { return new HashSet<string>(); }
    }

    public static bool IsLocked(string id) { return locked.Contains(id); }

    // Disables all but the two outputs in use, for normal sound and calls.
    public static void Lock(string output, string calls)
    {
        if (output == null || !Audio.IsActive(output)) { Unlock(); return; } // never leave the PC without sound
        if (known.Count == 0) known = Load();
        foreach (string id in Audio.ActiveOutputs())
            if (id != output && id != calls && !known.Contains(id) && Audio.IsOnScreen(id))
            {
                // Saved first, so that it can always be enabled again.
                File.AppendAllText(FilePath, id + Environment.NewLine);
                known.Add(id);
            }
        // This also works for one that isn't connected now. It then comes back disabled.
        foreach (string id in known)
            if (id != output && id != calls && !locked.Contains(id) && Audio.SetEnabled(id, false)) locked.Add(id);
    }

    // Enables one that is about to be used.
    public static void Open(string id)
    {
        if (!locked.Remove(id)) return;
        Audio.SetEnabled(id, true);
        for (int i = 0; i < 30 && !Audio.IsActive(id); i++) Thread.Sleep(50);
    }

    static void Unlock()
    {
        foreach (string id in locked) Audio.SetEnabled(id, true);
        locked.Clear();
    }

    // Gives everything back to Windows, also what an earlier run left disabled.
    public static void Release()
    {
        foreach (string id in Load()) Audio.SetEnabled(id, true);
        locked.Clear();
    }

    public static void Forget()
    {
        Release();
        File.Delete(FilePath);
        known.Clear();
    }
}

// ---------------------------------------------------------------- Start with Windows

static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Task Manager's Startup page records here when the user turns an entry off (odd first byte).
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    const string Name = App.Name;

    static string Command { get { return "\"" + Application.ExecutablePath + "\""; } }

    public static bool Enabled
    {
        get
        {
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
                if (run == null || run.GetValue(Name) == null) return false;
            using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey))
            {
                var state = approved == null ? null : approved.GetValue(Name) as byte[];
                return state == null || state.Length == 0 || (state[0] & 1) == 0;
            }
        }
    }

    public static void Set(bool on) { Set(on, Application.ExecutablePath); }

    // Whether the entry is for this exe and not for another copy.
    public static bool Starts(string exe)
    {
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            return run != null && ("\"" + exe + "\"").Equals(run.GetValue(Name) as string, StringComparison.OrdinalIgnoreCase);
    }

    public static void Remove(string exe) { if (Starts(exe)) Set(false); }

    public static void Set(bool on, string exe)
    {
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            if (on) run.SetValue(Name, "\"" + exe + "\""); else run.DeleteValue(Name, false);
        using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
            if (approved != null) approved.DeleteValue(Name, false);
    }

    // If the exe has been moved since startup was turned on, point the entry at the new place.
    public static void FollowMove()
    {
        try
        {
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                string old = run == null ? null : run.GetValue(Name) as string;
                if (old == null || old == Command) return;
                if (!File.Exists(old.Trim('"'))) run.SetValue(Name, Command); // otherwise it belongs to another copy, such as the installed one
            }
        }
        catch (Exception) { } // switching still works without it
    }
}

// ---------------------------------------------------------------- Setup

// Installs and removes QuickSwitch for the current user, without administrator rights. The setup is the program itself
// under a name with "Setup" in it.
static class Setup
{
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + App.Name;
    const string SettingFiles = "QuickSwitch.*.txt";
    public const string Updated = "--updated"; // starts the program with a message that it is updated

    public static string Folder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", App.Name); } }
    static string Exe { get { return Path.Combine(Folder, App.Name + ".exe"); } }
    static string StartMenu { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), App.Name + ".lnk"); } }
    static string Desktop { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), App.Name + ".lnk"); } }

    public static bool Installed { get { return File.Exists(Exe); } }
    public static bool IsInstalledCopy { get { return Exe.Equals(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase); } }
    public static bool OnDesktop { get { return File.Exists(Desktop); } }

    // Runs the setup or uninstaller if this start is for one of them.
    public static bool Handles(string[] args, out int result)
    {
        result = 0;
        bool remove = Array.IndexOf(args, "--uninstall") >= 0, quiet = Array.IndexOf(args, "--quiet") >= 0;
        if (!remove && Path.GetFileName(Application.ExecutablePath).IndexOf("Setup", StringComparison.OrdinalIgnoreCase) < 0) return false;
        Application.EnableVisualStyles();
        int replace = Array.IndexOf(args, "--replace");
        bool errors = Array.IndexOf(args, "--errors") >= 0; // only used by the updater
        try
        {
            if (quiet && !remove && replace >= 0 && replace + 1 < args.Length) Replace(args[replace + 1]);
            else if (quiet && remove) Remove(Array.IndexOf(args, "--delete-settings") >= 0);
            else if (quiet) Install(Array.IndexOf(args, "--startup") >= 0, Array.IndexOf(args, "--desktop") >= 0, null, errors);
            else using (var form = new SetupForm(remove)) Application.Run(form);
        }
        catch (Exception ex)
        {
            if (!quiet || errors) MessageBox.Show(ex.Message, App.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            result = 1;
        }
        return true;
    }

    // Copies the settings of another copy if settingsFrom is given.
    public static void Install(bool startup, bool desktop, string settingsFrom, bool updated)
    {
        CloseRunning();
        Directory.CreateDirectory(Folder);
        if (settingsFrom != null)
            foreach (string file in Directory.GetFiles(settingsFrom, SettingFiles)) File.Copy(file, Path.Combine(Folder, Path.GetFileName(file)), true);
        File.WriteAllBytes(Exe, File.ReadAllBytes(Application.ExecutablePath));
        AddShortcut(StartMenu);
        if (desktop) AddShortcut(Desktop);
        else RemoveShortcut(Desktop);
        Startup.Set(startup, Exe);
        using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            key.SetValue("DisplayName", App.Name);
            key.SetValue("DisplayVersion", App.Version);
            key.SetValue("Publisher", App.Name);
            key.SetValue("DisplayIcon", Exe);
            key.SetValue("InstallLocation", Folder);
            key.SetValue("UninstallString", "\"" + Exe + "\" --uninstall");
            key.SetValue("QuietUninstallString", "\"" + Exe + "\" --uninstall --quiet");
            key.SetValue("EstimatedSize", (int)(new FileInfo(Exe).Length / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Exe, updated ? Updated : "") { WorkingDirectory = Folder });
    }

    // Updates a portable copy where it is.
    static void Replace(string exe)
    {
        if (!File.Exists(exe)) throw new FileNotFoundException("QuickSwitch isn't there any more: " + exe);
        CloseRunning();
        string arguments = "";
        try
        {
            File.WriteAllBytes(exe, File.ReadAllBytes(Application.ExecutablePath));
            arguments = Updated;
        }
        finally { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, arguments) { WorkingDirectory = Path.GetDirectoryName(exe) }); }
    }

    public static void Remove(bool deleteSettings)
    {
        CloseRunning();
        IconGrid.GiveBack();
        try { SoundLock.Release(); }
        catch (Exception) { } // no sound devices
        Startup.Remove(Exe);
        RemoveShortcut(StartMenu);
        RemoveShortcut(Desktop);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
        if (deleteSettings && Directory.Exists(Folder))
            foreach (string file in Directory.GetFiles(Folder, SettingFiles)) File.Delete(file);
        if (!File.Exists(Exe)) return;
        // A running program can't delete itself, so this is done a moment later. The folder only goes if it is empty.
        var info = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c for /l %i in (1,1,20) do if exist \"%QS_EXE%\" (ping -n 2 127.0.0.1 >nul & del \"%QS_EXE%\") & rd \"%QS_FOLDER%\"");
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.WorkingDirectory = Path.GetTempPath();
        info.EnvironmentVariables["QS_EXE"] = Exe;
        info.EnvironmentVariables["QS_FOLDER"] = Folder;
        System.Diagnostics.Process.Start(info);
    }

    // The folder of a copy that is running from somewhere else and has settings, or null.
    public static string OtherCopy()
    {
        foreach (var process in Running())
            try
            {
                string folder = Path.GetDirectoryName(process.MainModule.FileName);
                if (!folder.Equals(Folder, StringComparison.OrdinalIgnoreCase) && Directory.GetFiles(folder, SettingFiles).Length > 0) return folder;
            }
            catch (Exception) { } // closed meanwhile
        return null;
    }

    static List<System.Diagnostics.Process> Running()
    {
        int own = System.Diagnostics.Process.GetCurrentProcess().Id;
        return new List<System.Diagnostics.Process>(System.Diagnostics.Process.GetProcessesByName(App.Name)).FindAll(p => p.Id != own);
    }

    // Asks running copies to close, so that they save the icon layout first.
    static void CloseRunning()
    {
        var running = Running();
        if (running.Count == 0) return;
        PostMessage((IntPtr)0xFFFF, App.CloseMessage, IntPtr.Zero, IntPtr.Zero);
        foreach (var process in running)
            if (!process.WaitForExit(5000)) { process.Kill(); process.WaitForExit(5000); }
    }

    static void AddShortcut(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic shortcut = shell.CreateShortcut(path);
        shortcut.TargetPath = Exe;
        shortcut.WorkingDirectory = Folder;
        shortcut.IconLocation = Exe + ",0";
        shortcut.Description = "Switch displays and sound";
        shortcut.Save();
    }

    // Only removes a shortcut to the installed program, not one to another copy.
    static void RemoveShortcut(string path)
    {
        if (!File.Exists(path)) return;
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        string target = shell.CreateShortcut(path).TargetPath;
        if (Exe.Equals(target, StringComparison.OrdinalIgnoreCase)) File.Delete(path);
    }

    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, int message, IntPtr w, IntPtr l);
}

class SetupForm : ScaledForm
{
    public SetupForm(bool remove)
    {
        bool update = Setup.Installed;
        Text = App.Name + (remove ? "" : " " + App.Version + " setup");
        ShowInTaskbar = true;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Padding = new Padding(16) };
        var text = new Label { AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(3, 3, 3, 12) };
        text.Text = remove ? "Remove QuickSwitch from this PC?"
            : (update ? "QuickSwitch is already installed and will be updated. Your settings are kept." : "QuickSwitch will be installed for you only, in:\n" + Setup.Folder);
        layout.Controls.Add(text);
        string other = remove || update ? null : Setup.OtherCopy();
        var settings = Box(layout, remove ? "Also delete my settings and saved icon layouts" : "Use the settings of the copy that is running now", !remove, remove || other != null);
        var startup = Box(layout, "Start with Windows", !update || Startup.Enabled, !remove);
        var desktop = Box(layout, "Add a shortcut to the desktop", Setup.OnDesktop, !remove);
        var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 10, 0, 0) };
        var ok = new FitButton { Text = remove ? "Remove" : update ? "Update" : "Install", AutoSize = true };
        var cancel = new FitButton { Text = "Cancel", AutoSize = true };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
        cancel.Click += delegate { Close(); };
        ok.Click += delegate
        {
            Enabled = false;
            try
            {
                if (remove) Setup.Remove(settings.Checked);
                else Setup.Install(startup.Checked, desktop.Checked, other != null && settings.Checked ? other : null, false);
                MessageBox.Show(this, remove ? "QuickSwitch has been removed." : "QuickSwitch is running. Its icon is by the clock; it may be behind the small arrow.", App.Name);
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, App.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                Enabled = true;
            }
        };
    }

    static CheckBox Box(TableLayoutPanel layout, string text, bool isChecked, bool shown)
    {
        var box = new CheckBox { Text = text, AutoSize = true, Checked = isChecked };
        if (shown) layout.Controls.Add(box);
        return box;
    }
}

// ---------------------------------------------------------------- Updates

// Finds and installs newer releases from GitHub. Only goes online when the user asks for it.
static class Updater
{
    const string Repo = "markhanic/QuickSwitch";
    const string LatestUrl = "https://api.github.com/repos/" + Repo + "/releases/latest";
    const string ReleasesUrl = "https://github.com/" + Repo + "/releases/";
    const string SetupName = "QuickSwitch-Setup.exe";

    public class Release { public Version Version; public string Page, Url, Hash; }

    // The latest release if it is newer than this program, otherwise null.
    public static Release Find()
    {
        string json;
        using (var web = Web()) json = web.DownloadString(LatestUrl);
        var latest = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        var version = new Version(((string)latest["tag_name"]).TrimStart('v'));
        if (version <= new Version(App.Version)) return null;
        var release = new Release { Version = version, Page = ReleasesUrl + "tag/" + latest["tag_name"] };
        foreach (Dictionary<string, object> file in (System.Collections.IEnumerable)latest["assets"])
        {
            if (!SetupName.Equals(file["name"])) continue;
            object hash;
            release.Url = (string)file["browser_download_url"];
            if (file.TryGetValue("digest", out hash)) release.Hash = hash as string;
        }
        if (release.Url == null || !release.Url.StartsWith(ReleasesUrl) || release.Hash == null || !release.Hash.StartsWith("sha256:"))
            throw new InvalidDataException("Version " + version + " is out, but it can't be installed from here. Get it from " + ReleasesUrl);
        return release;
    }

    // Downloads the setup, and returns its path if the file is exactly the one that was released.
    public static string Download(Release release)
    {
        CleanUp();
        byte[] data;
        using (var web = Web()) data = web.DownloadData(release.Url);
        using (var sha = System.Security.Cryptography.SHA256.Create())
            if (BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant() != release.Hash.Substring(7).ToLowerInvariant())
                throw new InvalidDataException("The download was damaged. Nothing has been changed. Try again later.");
        string folder = TempFolders + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, SetupName);
        File.WriteAllBytes(path, data);
        return path;
    }

    // Starts the setup, which closes this program, replaces it and starts it again.
    public static void Install(string setup)
    {
        string arguments = Setup.IsInstalledCopy
            ? "--quiet --errors" + (Startup.Enabled ? " --startup" : "") + (Setup.OnDesktop ? " --desktop" : "")
            : "--quiet --errors --replace \"" + Application.ExecutablePath + "\"";
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(setup, arguments) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
    }

    static string TempFolders { get { return Path.Combine(Path.GetTempPath(), App.Name + "-update-"); } }

    // Removes the setup of an earlier update.
    public static void CleanUp()
    {
        try
        {
            foreach (string folder in Directory.GetDirectories(Path.GetTempPath(), App.Name + "-update-*"))
            {
                File.Delete(Path.Combine(folder, SetupName));
                Directory.Delete(folder);
            }
        }
        catch (Exception) { } // still in use; the next update removes it
    }

    static System.Net.WebClient Web()
    {
        System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;
        var web = new System.Net.WebClient { Encoding = Encoding.UTF8 };
        web.Headers["User-Agent"] = "QuickSwitch"; // GitHub requires a name
        return web;
    }
}

class UpdateForm : ScaledForm
{
    public UpdateForm(Updater.Release release)
    {
        Text = "QuickSwitch update";
        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Padding = new Padding(16) };
        var text = new Label { AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(3, 3, 3, 6) };
        text.Text = "QuickSwitch " + release.Version + " is available. You have " + App.Version + ".\nQuickSwitch restarts when it is updated. Your settings are kept.";
        var news = new LinkLabel { Text = "What's new", AutoSize = true, Margin = new Padding(3, 3, 3, 12) };
        news.LinkClicked += delegate { System.Diagnostics.Process.Start(release.Page); };
        var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0) };
        var update = new FitButton { Text = "Update", AutoSize = true };
        var cancel = new FitButton { Text = "Not now", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(update);
        buttons.Controls.Add(cancel);
        layout.Controls.Add(text);
        layout.Controls.Add(news);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = update;
        CancelButton = cancel;
        update.Click += delegate
        {
            update.Enabled = false;
            update.Text = "Updating...";
            var worker = new BackgroundWorker();
            worker.DoWork += delegate { Updater.Install(Updater.Download(release)); };
            worker.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
            {
                if (IsDisposed || e.Error == null) return; // the setup closes the program
                text.Text = "Couldn't update: " + e.Error.Message;
                update.Text = "Try again";
                update.Enabled = true;
            };
            worker.RunWorkerAsync();
        };
    }
}

// ---------------------------------------------------------------- Profiles

class Profile
{
    public string Name = "";
    public Keys Keys;
    // One entry per Device.Kinds; an empty id means "don't change".
    public string[] Ids = { "", "", "" }, DeviceNames = { "", "", "" };
    public ScreenSetup Screens; // which screens are on and how; null leaves them as they are

    // Switches only the parts that differ from the current setup.
    // Returns true if screens were turned on or off or rearranged, which can make sound devices come and go.
    public bool Apply(out List<string> changed, out List<string> failed)
    {
        bool screensChanged = false;
        changed = new List<string>();
        failed = new List<string>();
        for (int i = 0; i < Ids.Length; i++)
        {
            if (Ids[i] == "") continue;
            try
            {
                if (i == 0 && Screens != null)
                {
                    if (Screens.IsActive(Ids[0])) continue;
                    IconKeeper.BeforeSwitch();
                    int rc = Screens.Apply(Ids[0]);
                    IconKeeper.AfterSwitch();
                    if (rc == 1168) failed.Add(DeviceNames[0] + " isn't connected"); // 1168: not found
                    else if (rc != 0) throw new Win32Exception(rc);
                    else { screensChanged = true; changed.Add(DeviceNames[0]); }
                    continue;
                }
                var device = Device.List(Device.Kinds[i]).Find(d => d.Id == Ids[i]);
                if (device == null && i > 0 && screensChanged) continue; // may appear in a moment; see SettleSound
                if (device == null) failed.Add(DeviceNames[i] + (i == 0 ? " isn't connected or is turned off" : " isn't connected"));
                else if (!device.IsCurrent) { device.Switch(); changed.Add(device.Name); }
            }
            catch (Exception ex) { failed.Add(DeviceNames[i] + ": " + ex.Message); }
        }
        return screensChanged;
    }

    // Selects the sound devices again if Windows changed them. Returns the names of any that are missing.
    public List<string> SettleSound()
    {
        var missing = new List<string>();
        for (int i = 1; i < Ids.Length; i++)
        {
            if (Ids[i] == "") continue;
            var device = Device.List(Device.Kinds[i]).Find(d => d.Id == Ids[i]);
            if (device == null) missing.Add(DeviceNames[i]);
            else if (!device.IsCurrent) device.Switch();
        }
        return missing;
    }

    public bool IsActive(List<Device> connected)
    {
        if (Screens != null && !Screens.IsActive(Ids[0])) return false;
        for (int i = 0; i < Ids.Length; i++)
            if (Ids[i] != "" && !connected.Exists(d => d.Kind == Device.Kinds[i] && d.Id == Ids[i] && d.IsCurrent)) return false;
        return true;
    }

    // Kept next to the exe. One profile per line: key code, name, id and name for each device kind,
    // then the screen setup if it has one (tab separated).
    static string FilePath { get { return Path.Combine(Store.Folder, "QuickSwitch.profiles.txt"); } }

    public static List<Profile> Load()
    {
        var result = new List<Profile>();
        if (!File.Exists(FilePath)) return result;
        foreach (string line in File.ReadAllLines(FilePath))
        {
            string[] f = line.Split('\t');
            int code;
            if (f.Length < 8 || !int.TryParse(f[0], out code)) continue;
            result.Add(new Profile { Keys = (Keys)code, Name = f[1],
                Ids = new[] { f[2], f[4], f[6] }, DeviceNames = new[] { f[3], f[5], f[7] },
                Screens = f.Length > 8 ? ScreenSetup.Parse(f[8]) : null });
        }
        return result;
    }

    public static void Save(List<Profile> profiles)
    {
        var lines = new List<string>();
        foreach (var p in profiles)
        {
            string line = (int)p.Keys + "\t" + p.Name.Replace('\t', ' ');
            for (int i = 0; i < p.Ids.Length; i++) line += "\t" + p.Ids[i] + "\t" + p.DeviceNames[i].Replace('\t', ' ');
            lines.Add(line + "\t" + p.Screens);
        }
        File.WriteAllLines(FilePath, lines.ToArray());
    }
}

class ProfileForm : ScaledForm
{
    class Choice
    {
        public string Id, Name, Label;
        public override string ToString() { return Label; }
    }

    class Row
    {
        public TextBox Name;
        public ComboBox[] Devices = new ComboBox[3];
        public HotkeyBox Hotkey;
        public ScreenSetup Screens;
        public Button ScreensButton;
    }

    readonly List<ScreenConfig> known = new List<ScreenConfig>(); // every screen on now or used by a profile

    readonly List<Row> rows = new List<Row>();
    readonly List<Device>[] connected = new List<Device>[3];
    readonly TableLayoutPanel grid = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 7, Margin = new Padding(0) };
    readonly Label status = new Label { AutoSize = true, ForeColor = Color.Firebrick, Margin = new Padding(3, 8, 3, 8) };

    public ProfileForm(List<Profile> current, Func<List<Profile>, string> trySave)
    {
        Text = "QuickSwitch profiles";

        for (int i = 0; i < 3; i++)
        {
            try { connected[i] = Device.List(Device.Kinds[i]); }
            catch (Exception) { connected[i] = new List<Device>(); } // saved choices are still kept
        }
        try { known.AddRange(Displays.CurrentScreens()); } catch (Exception) { }
        foreach (var p in current)
            if (p.Screens != null)
                foreach (var s in p.Screens.Screens)
                    if (!known.Exists(k => k.Id == s.Id)) { var off = s.Clone(); off.On = false; known.Add(off); }
        foreach (var s in known)
            if (!connected[0].Exists(d => d.Id == s.Id)) connected[0].Add(new Device { Kind = "display", Id = s.Id, Name = s.Name });

        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Padding = new Padding(12) };
        Controls.Add(layout);
        layout.Controls.Add(new Label { AutoSize = true, Margin = new Padding(3, 0, 3, 10),
            Text = "A profile switches everything you choose here at once. Anything that already matches is left alone." });
        layout.Controls.Add(grid);
        foreach (string title in new[] { "Name", Device.Title("display"), "Screens", Device.Title("output"), Device.Title("input"), "Hotkey", "" })
            grid.Controls.Add(new Label { Text = title, AutoSize = true, Font = new Font(Font, FontStyle.Bold) });
        foreach (var p in current) AddRow(p);
        if (current.Count == 0) AddRow(FromCurrentSetup());

        var add = new FitButton { Text = "Add profile", AutoSize = true };
        add.Click += delegate { AddRow(FromCurrentSetup()); rows[rows.Count - 1].Name.Focus(); };
        layout.Controls.Add(add);
        layout.Controls.Add(status);

        var save = new FitButton { Text = "Save", AutoSize = true };
        var cancel = new FitButton { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Right };
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        layout.Controls.Add(buttons);
        AcceptButton = save;
        CancelButton = cancel;
        save.Click += delegate
        {
            var wanted = new List<Profile>();
            string error = null;
            foreach (var row in rows)
            {
                var p = Read(row);
                if (p.Name == "") error = "Give every profile a name.";
                else if (string.Concat(p.Ids) == "") error = p.Name + " doesn't change anything yet. Choose a display or sound device.";
                else if (p.Screens != null && !p.Screens.Screens.Exists(s => s.On && s.Id == p.Ids[0])) error = p.Name + ": the primary display is turned off under Screens.";
                if (error != null) break;
                wanted.Add(p);
            }
            if (error == null) error = trySave(wanted);
            if (error == null) DialogResult = DialogResult.OK;
            else status.Text = error;
        };
        Shown += delegate { Activate(); };
    }

    // New profiles start with the display and sound in use now.
    Profile FromCurrentSetup()
    {
        int number = rows.Count + 1;
        while (rows.Exists(r => r.Name.Text == "Profile " + number)) number++;
        var p = new Profile { Name = "Profile " + number, Screens = WithAllKnown(null) };
        for (int i = 0; i < 2; i++)
        {
            var device = connected[i].Find(d => d.IsCurrent);
            if (device != null) { p.Ids[i] = device.Id; p.DeviceNames[i] = device.Name; }
        }
        return p;
    }

    // A copy to edit that also lists screens the setup doesn't mention, turned off. Starts from the current screens if there is none.
    ScreenSetup WithAllKnown(ScreenSetup setup)
    {
        var copy = setup == null ? new ScreenSetup() : setup.Clone();
        foreach (var k in known)
        {
            if (copy.Screens.Exists(s => s.Id == k.Id)) continue;
            var add = k.Clone();
            if (setup != null) add.On = false;
            copy.Screens.Add(add);
        }
        return copy;
    }

    void EditScreens(Row row)
    {
        var primary = (Choice)row.Devices[0].SelectedItem;
        var setup = WithAllKnown(row.Screens);
        if (setup.Screens.Count == 0) { status.Text = "Couldn't read the screens."; return; }
        string id = primary.Id != "" ? primary.Id : (connected[0].Find(d => d.IsCurrent) ?? connected[0][0]).Id;
        using (var f = new ScreenForm(row.Name.Text, setup, id))
        {
            if (f.ShowDialog(this) != DialogResult.OK) return;
            row.Screens = f.Setup;
            foreach (Choice c in row.Devices[0].Items) if (c.Id == f.Primary.Id) { row.Devices[0].SelectedItem = c; break; }
        }
        Describe(row);
    }

    static void Describe(Row row)
    {
        var s = row.Screens;
        row.ScreensButton.Text = s == null ? "Set up..." : s.Screens.FindAll(x => x.On).Count + " of " + s.Screens.Count + " on...";
    }

    static Profile Read(Row row)
    {
        var p = new Profile { Name = row.Name.Text.Trim(), Keys = row.Hotkey.Target.Keys, Screens = row.Screens };
        for (int i = 0; i < 3; i++)
        {
            var choice = (Choice)row.Devices[i].SelectedItem;
            p.Ids[i] = choice.Id;
            p.DeviceNames[i] = choice.Name;
        }
        return p;
    }

    void AddRow(Profile p)
    {
        var row = new Row();
        var controls = new List<Control>();
        row.Name = new TextBox { Text = p.Name, Width = Font.Height * 9 };
        controls.Add(row.Name);
        for (int i = 0; i < 3; i++)
        {
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Font.Height * 15 };
            box.Items.Add(new Choice { Id = "", Name = "", Label = "Don't change" });
            box.SelectedIndex = 0;
            foreach (var d in connected[i])
            {
                box.Items.Add(new Choice { Id = d.Id, Name = d.Name, Label = d.Name });
                if (d.Id == p.Ids[i]) box.SelectedIndex = box.Items.Count - 1;
            }
            if (p.Ids[i] != "" && box.SelectedIndex == 0)
            {
                box.Items.Add(new Choice { Id = p.Ids[i], Name = p.DeviceNames[i], Label = p.DeviceNames[i] + " (not connected)" });
                box.SelectedIndex = box.Items.Count - 1;
            }
            foreach (var item in box.Items)
                box.DropDownWidth = Math.Max(box.DropDownWidth, TextRenderer.MeasureText(item.ToString(), Font).Width + 8);
            row.Devices[i] = box;
            controls.Add(box);
            if (i > 0) continue;
            row.Screens = p.Screens;
            row.ScreensButton = new FitButton { AutoSize = true };
            row.ScreensButton.Click += delegate { EditScreens(row); };
            Describe(row);
            controls.Add(row.ScreensButton);
        }
        row.Hotkey = new HotkeyBox { Target = new Hotkey(), Width = Font.Height * 8, Report = s => status.Text = s };
        row.Hotkey.Set(p.Keys);
        controls.Add(row.Hotkey);
        var remove = new FitButton { Text = "Remove", AutoSize = true, TabStop = false };
        remove.Click += delegate
        {
            rows.Remove(row);
            foreach (var c in controls) { grid.Controls.Remove(c); c.Dispose(); }
        };
        controls.Add(remove);
        grid.Controls.AddRange(controls.ToArray());
        rows.Add(row);
    }
}

// ---------------------------------------------------------------- Displays

class DisplayInfo
{
    public string Id, Name, SourceName; // Id is the monitor's device path, which survives restarts
    public bool IsPrimary;
    public Rectangle Bounds;
    public int Dpi; // only filled in by IconKeeper
}

static partial class Displays
{
    const uint QDC_ONLY_ACTIVE_PATHS = 2;
    const uint SDC_USE_SUPPLIED = 0x20, SDC_VALIDATE = 0x40, SDC_APPLY = 0x80, SDC_SAVE = 0x200;
    const int ERROR_INSUFFICIENT_BUFFER = 122, ERROR_NOT_FOUND = 1168;

    public static List<DisplayInfo> List()
    {
        PathInfo[] paths; ModeInfo[] modes;
        Query(QDC_ONLY_ACTIVE_PATHS, out paths, out modes);
        var bySource = new Dictionary<string, DisplayInfo>();
        var result = new List<DisplayInfo>();
        foreach (var p in paths)
        {
            if (p.SourceModeIdx >= modes.Length) continue;
            var target = new TargetName();
            target.Type = 2; target.Size = Marshal.SizeOf(typeof(TargetName));
            target.Adapter = p.TargetAdapter; target.Id = p.TargetId;
            string name = GetTargetName(ref target) == 0 ? target.FriendlyName : "";
            if (string.IsNullOrEmpty(name)) name = "Display";
            name = Names.For("display", target.DevicePath, name);

            string source = SourceOf(p);
            DisplayInfo known;
            if (bySource.TryGetValue(source, out known)) { known.Name += " + " + name; continue; } // mirrored
            var m = modes[p.SourceModeIdx];
            var info = new DisplayInfo { Id = target.DevicePath, Name = name, SourceName = source, IsPrimary = m.X == 0 && m.Y == 0,
                Bounds = new Rectangle(m.X, m.Y, (int)(m.U0 & 0xFFFFFFFF), (int)(m.U0 >> 32)) }; // U0: width, height
            bySource[source] = info;
            result.Add(info);
        }
        // Tell identical monitors apart by their Windows display number.
        foreach (var d in result)
            d.Name += "  (" + d.SourceName.Replace(@"\\.\DISPLAY", "Display ") + ")";
        return result;
    }

    // The primary display is the one at 0,0, so shift the whole layout to put the chosen one there.
    // Resolution, refresh rate and relative arrangement are unchanged.
    public static int MakePrimary(DisplayInfo display, bool validateOnly)
    {
        PathInfo[] paths; ModeInfo[] modes;
        Query(QDC_ONLY_ACTIVE_PATHS, out paths, out modes);
        foreach (var p in paths)
        {
            if (p.SourceModeIdx >= modes.Length || SourceOf(p) != display.SourceName) continue;
            int dx = modes[p.SourceModeIdx].X, dy = modes[p.SourceModeIdx].Y;
            for (int i = 0; i < modes.Length; i++)
                if (modes[i].InfoType == 1) { modes[i].X -= dx; modes[i].Y -= dy; }
            uint flags = SDC_USE_SUPPLIED | (validateOnly ? SDC_VALIDATE : SDC_APPLY | SDC_SAVE);
            return SetDisplayConfig(paths.Length, paths, modes.Length, modes, flags);
        }
        return ERROR_NOT_FOUND;
    }

    static string SourceOf(PathInfo p)
    {
        var s = new SourceName();
        s.Type = 1; s.Size = Marshal.SizeOf(typeof(SourceName));
        s.Adapter = p.SourceAdapter; s.Id = p.SourceId;
        int rc = GetSourceName(ref s);
        if (rc != 0) throw new Win32Exception(rc);
        return s.GdiName;
    }

    static void Query(uint flags, out PathInfo[] paths, out ModeInfo[] modes)
    {
        int rc;
        do
        {
            int np, nm;
            rc = GetDisplayConfigBufferSizes(flags, out np, out nm);
            if (rc != 0) throw new Win32Exception(rc);
            paths = new PathInfo[np]; modes = new ModeInfo[nm];
            rc = QueryDisplayConfig(flags, ref np, paths, ref nm, modes, IntPtr.Zero);
            Array.Resize(ref paths, np); Array.Resize(ref modes, nm);
        } while (rc == ERROR_INSUFFICIENT_BUFFER); // layout changed between the two calls
        if (rc != 0) throw new Win32Exception(rc);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PathInfo
    {
        public Luid SourceAdapter; public uint SourceId, SourceModeIdx, SourceStatus;
        public Luid TargetAdapter; public uint TargetId, TargetModeIdx, Technology, Rotation, Scaling,
            RefreshNum, RefreshDen, ScanLine, Available, TargetStatus;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Luid { public uint Low; public int High; }

    // 64 bytes; X and Y are only meaningful for source modes (InfoType 1). U0-U5 carry the rest untouched.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    struct ModeInfo
    {
        [FieldOffset(0)] public uint InfoType;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid Adapter;
        [FieldOffset(16)] public ulong U0;
        [FieldOffset(24)] public ulong U1;
        [FieldOffset(32)] public ulong U2;
        [FieldOffset(40)] public ulong U3;
        [FieldOffset(48)] public ulong U4;
        [FieldOffset(56)] public ulong U5;
        [FieldOffset(28)] public int X;
        [FieldOffset(32)] public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SourceName
    {
        public int Type, Size; public Luid Adapter; public uint Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string GdiName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TargetName
    {
        public int Type, Size; public Luid Adapter; public uint Id;
        public uint Flags, Technology; public ushort Manufacturer, Product; public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out int paths, out int modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref int np, [In, Out] PathInfo[] paths, ref int nm, [In, Out] ModeInfo[] modes, IntPtr topology);
    [DllImport("user32.dll")] static extern int SetDisplayConfig(int np, [In] PathInfo[] paths, int nm, [In] ModeInfo[] modes, uint flags);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] static extern int GetSourceName(ref SourceName name);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] static extern int GetTargetName(ref TargetName name);
}

// ---------------------------------------------------------------- Screen setups

// How one screen is set up: on or off, position, resolution and refresh rate.
class ScreenConfig
{
    public string Id, Name;
    public bool On;
    public Rectangle Bounds;
    public uint Rotation, Scaling, RefreshNum, RefreshDen, ScanLine, SourceId, PixelFormat;
    public ulong[] Signal;               // exact video timing as Windows reported it; null after choosing another rate
    public int[] Rates = new int[0];     // refresh rates the screen offers at this resolution

    public double Hz { get { return RefreshDen == 0 ? 0 : (double)RefreshNum / RefreshDen; } }

    public ScreenConfig Clone() { return (ScreenConfig)MemberwiseClone(); }

    public void SetRate(int hz)
    {
        if ((int)Math.Round(Hz) == hz) return;
        RefreshNum = (uint)hz;
        RefreshDen = 1;
        Signal = null;
    }

    public override string ToString()
    {
        return string.Join("|", new[] { Id, On ? "1" : "0", Bounds.X + "", Bounds.Y + "", Bounds.Width + "", Bounds.Height + "",
            Rotation + "", Scaling + "", RefreshNum + "", RefreshDen + "", ScanLine + "", SourceId + "", PixelFormat + "",
            Signal == null ? "" : string.Join(",", Signal), string.Join(",", Rates), Name.Replace('|', ' ').Replace(';', ' ').Replace('\t', ' ') });
    }

    public static ScreenConfig Parse(string text)
    {
        string[] f = text.Split('|');
        return new ScreenConfig
        {
            Id = f[0], On = f[1] == "1", Bounds = new Rectangle(int.Parse(f[2]), int.Parse(f[3]), int.Parse(f[4]), int.Parse(f[5])),
            Rotation = uint.Parse(f[6]), Scaling = uint.Parse(f[7]), RefreshNum = uint.Parse(f[8]), RefreshDen = uint.Parse(f[9]),
            ScanLine = uint.Parse(f[10]), SourceId = uint.Parse(f[11]), PixelFormat = uint.Parse(f[12]),
            Signal = f[13] == "" ? null : Array.ConvertAll(f[13].Split(','), ulong.Parse),
            Rates = f[14] == "" ? new int[0] : Array.ConvertAll(f[14].Split(','), int.Parse), Name = f[15]
        };
    }
}

class ScreenSetup
{
    public List<ScreenConfig> Screens = new List<ScreenConfig>();
    List<ScreenConfig> result; // what Windows made of this setup, in case it adjusted something

    public static ScreenSetup FromCurrent() { return new ScreenSetup { Screens = Displays.CurrentScreens() }; }

    public ScreenSetup Clone() { return new ScreenSetup { Screens = Screens.ConvertAll(s => s.Clone()) }; }

    public override string ToString() { return string.Join(";", Screens.ConvertAll(s => s.ToString()).ToArray()); }

    public static ScreenSetup Parse(string text)
    {
        if (text == "") return null;
        return new ScreenSetup { Screens = new List<ScreenConfig>(Array.ConvertAll(text.Split(';'), ScreenConfig.Parse)) };
    }

    // Screens that aren't part of a setup normally stay as they are. This makes the ones connected now turn off instead.
    public void TurnOffOthers()
    {
        foreach (string id in Displays.ConnectedIds())
            if (!Screens.Exists(s => s.Id == id)) Screens.Add(new ScreenConfig { Id = id, On = false, Name = "", Rates = new int[0] });
    }

    public bool IsActive(string primaryId)
    {
        var now = Displays.CurrentScreens();
        return Same(now, result) || Same(now, Displays.Plan(Screens, primaryId, now));
    }

    // Returns 0, or a Windows error code.
    public int Apply(string primaryId)
    {
        int rc = Displays.ApplyScreens(Screens, primaryId, false);
        if (rc == 0) result = Displays.CurrentScreens();
        return rc;
    }

    static bool Same(List<ScreenConfig> a, List<ScreenConfig> b)
    {
        if (a == null || b == null || a.Count != b.Count) return false;
        return a.TrueForAll(x => b.Exists(y => x.Id == y.Id && x.Bounds == y.Bounds && x.Rotation == y.Rotation && Math.Abs(x.Hz - y.Hz) < 0.5));
    }
}

// Keeps screens next to each other, as Windows requires, without overlaps.
static class Arrange
{
    public static void Tidy(List<ScreenConfig> screens, string primaryId)
    {
        var left = new List<ScreenConfig>(screens);
        var placed = new List<Rectangle>();
        var next = left.Find(s => s.Id == primaryId) ?? (left.Count > 0 ? left[0] : null);
        while (next != null)
        {
            if (placed.Count > 0 && !Fits(next.Bounds, placed)) next.Bounds = Attach(next.Bounds, placed);
            placed.Add(next.Bounds);
            left.Remove(next);
            next = left.Find(s => Fits(s.Bounds, placed));
            if (next == null && left.Count > 0)
            {
                left.Sort((a, b) => Distance(a.Bounds, Attach(a.Bounds, placed)).CompareTo(Distance(b.Bounds, Attach(b.Bounds, placed))));
                next = left[0];
            }
        }
    }

    static bool Fits(Rectangle r, List<Rectangle> placed)
    {
        return !placed.Exists(o => o.IntersectsWith(r)) && placed.Exists(o => Rectangle.Inflate(o, 1, 1).IntersectsWith(r));
    }

    // The closest free spot against the edge of a placed screen, lining up tops, bottoms or sides when nearly level.
    public static Rectangle Attach(Rectangle r, List<Rectangle> placed)
    {
        var best = r;
        double bestDistance = double.MaxValue;
        foreach (var o in placed)
        {
            int x = Along(r.X, r.Width, o.X, o.Width), y = Along(r.Y, r.Height, o.Y, o.Height);
            foreach (var p in new[] { new Point(o.Right, y), new Point(o.X - r.Width, y), new Point(x, o.Bottom), new Point(x, o.Y - r.Height) })
            {
                var spot = new Rectangle(p, r.Size);
                if (placed.Exists(q => q.IntersectsWith(spot)) || Distance(r, spot) >= bestDistance) continue;
                best = spot;
                bestDistance = Distance(r, spot);
            }
        }
        return best;
    }

    static int Along(int at, int size, int otherAt, int otherSize)
    {
        if (Math.Abs(at - otherAt) < 80) return otherAt;
        if (Math.Abs(at + size - otherAt - otherSize) < 80) return otherAt + otherSize - size;
        return Math.Max(otherAt - size + 100, Math.Min(at, otherAt + otherSize - 100));
    }

    static double Distance(Rectangle a, Rectangle b) { double x = a.X - b.X, y = a.Y - b.Y; return x * x + y * y; }
}

static partial class Displays
{
    const uint QDC_ALL_PATHS = 1, SDC_ALLOW_CHANGES = 0x400, NO_MODE = 0xFFFFFFFF;

    // The screens that are on now.
    public static List<ScreenConfig> CurrentScreens()
    {
        PathInfo[] paths; ModeInfo[] modes;
        Query(QDC_ONLY_ACTIVE_PATHS, out paths, out modes);
        var names = List();
        var result = new List<ScreenConfig>();
        foreach (var p in paths)
        {
            if (p.SourceModeIdx >= modes.Length) continue;
            var m = modes[p.SourceModeIdx];
            string source = SourceOf(p), id = TargetOf(p).DevicePath;
            var known = names.Find(d => d.Id == id);
            var s = new ScreenConfig
            {
                Id = id, Name = known == null ? "Display" : known.Name, On = true,
                Bounds = new Rectangle(m.X, m.Y, (int)(m.U0 & 0xFFFFFFFF), (int)(m.U0 >> 32)), PixelFormat = (uint)(m.U1 & 0xFFFFFFFF),
                Rotation = p.Rotation, Scaling = p.Scaling, RefreshNum = p.RefreshNum, RefreshDen = p.RefreshDen, ScanLine = p.ScanLine, SourceId = p.SourceId
            };
            if (p.TargetModeIdx < modes.Length)
            {
                var t = modes[p.TargetModeIdx];
                s.Signal = new[] { t.U0, t.U1, t.U2, t.U3, t.U4, t.U5 };
            }
            s.Rates = RatesOf(source, s.Bounds.Size);
            result.Add(s);
        }
        return result;
    }

    static int[] RatesOf(string source, Size size)
    {
        var rates = new SortedSet<int>();
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf(typeof(DevMode)) };
        for (int i = 0; EnumDisplaySettings(source, i, ref mode); i++)
            if (mode.Width == size.Width && mode.Height == size.Height && mode.Frequency > 1) rates.Add(mode.Frequency);
        return new List<int>(rates).ToArray();
    }

    static Dictionary<string, List<PathInfo>> ConnectedPaths()
    {
        PathInfo[] paths; ModeInfo[] modes;
        Query(QDC_ALL_PATHS, out paths, out modes);
        var ids = new Dictionary<string, string>();
        var result = new Dictionary<string, List<PathInfo>>();
        foreach (var p in paths)
        {
            if (p.Available == 0) continue;
            string target = p.TargetAdapter.High + ":" + p.TargetAdapter.Low + ":" + p.TargetId, id;
            if (!ids.TryGetValue(target, out id)) ids[target] = id = TargetOf(p).DevicePath ?? "";
            if (id == "") continue;
            if (!result.ContainsKey(id)) result[id] = new List<PathInfo>();
            result[id].Add(p);
        }
        return result;
    }

    // What the setup comes to with the screens connected now: only the ones that will be on, tidied, primary at 0,0.
    // Returns null if the primary isn't available.
    public static List<ScreenConfig> Plan(List<ScreenConfig> wanted, string primaryId, List<ScreenConfig> now)
    {
        List<string> connected = null;
        var plan = new List<ScreenConfig>();
        foreach (var s in wanted)
        {
            if (!s.On) continue;
            if (!now.Exists(n => n.Id == s.Id))
            {
                if (connected == null) connected = new List<string>(ConnectedPaths().Keys);
                if (!connected.Contains(s.Id)) continue;
            }
            plan.Add(s.Clone());
        }
        foreach (var n in now) // a screen this setup has never seen stays on
            if (!wanted.Exists(s => s.Id == n.Id)) plan.Add(n.Clone());
        var primary = plan.Find(s => s.Id == primaryId);
        if (primary == null) return null;
        Arrange.Tidy(plan, primaryId);
        var origin = primary.Bounds.Location;
        foreach (var s in plan) s.Bounds.Offset(-origin.X, -origin.Y);
        return plan;
    }

    // Every screen that is connected, whether it is used or not.
    public static HashSet<string> ConnectedIds() { return new HashSet<string>(ConnectedPaths().Keys); }

    public static int ApplyScreens(List<ScreenConfig> wanted, string primaryId, bool validateOnly)
    {
        var plan = Plan(wanted, primaryId, CurrentScreens());
        if (plan == null) return ERROR_NOT_FOUND;
        var connected = ConnectedPaths();
        var chosen = new Dictionary<ScreenConfig, PathInfo>();
        var used = new HashSet<uint>();
        // Keep each screen's Windows display number where possible, then give the rest a free one.
        for (int pass = 0; pass < 2; pass++)
            foreach (var s in plan)
            {
                if (chosen.ContainsKey(s)) continue;
                var options = connected[s.Id].FindAll(p => !used.Contains(p.SourceId) && (pass == 1 || p.SourceId == s.SourceId));
                if (options.Count == 0) continue;
                chosen[s] = options[0];
                used.Add(options[0].SourceId);
            }

        var paths = new List<PathInfo>();
        var modes = new List<ModeInfo>();
        foreach (var s in plan)
        {
            if (!chosen.ContainsKey(s)) return ERROR_NOT_FOUND;
            var p = chosen[s];
            p.SourceModeIdx = (uint)modes.Count;
            var source = new ModeInfo { InfoType = 1, Id = p.SourceId, Adapter = p.SourceAdapter };
            source.U0 = (uint)s.Bounds.Width | (ulong)(uint)s.Bounds.Height << 32;
            source.U1 = s.PixelFormat;
            source.X = s.Bounds.X;
            source.Y = s.Bounds.Y;
            modes.Add(source);
            p.TargetModeIdx = NO_MODE;
            if (s.Signal != null)
            {
                p.TargetModeIdx = (uint)modes.Count;
                modes.Add(new ModeInfo { InfoType = 2, Id = p.TargetId, Adapter = p.TargetAdapter,
                    U0 = s.Signal[0], U1 = s.Signal[1], U2 = s.Signal[2], U3 = s.Signal[3], U4 = s.Signal[4], U5 = s.Signal[5] });
            }
            p.Rotation = s.Rotation;
            p.Scaling = s.Scaling;
            p.RefreshNum = s.RefreshNum;
            p.RefreshDen = s.RefreshDen;
            p.ScanLine = s.ScanLine;
            p.Flags = 1; // active
            paths.Add(p);
        }
        uint flags = SDC_USE_SUPPLIED | SDC_ALLOW_CHANGES | (validateOnly ? SDC_VALIDATE : SDC_APPLY | SDC_SAVE);
        return SetDisplayConfig(paths.Count, paths.ToArray(), modes.Count, modes.ToArray(), flags);
    }

    static TargetName TargetOf(PathInfo p)
    {
        var target = new TargetName { Type = 2, Size = Marshal.SizeOf(typeof(TargetName)), Adapter = p.TargetAdapter, Id = p.TargetId };
        GetTargetName(ref target);
        return target;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int X, Y, Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public ushort LogPixels;
        public int BitsPerPixel, Width, Height, Flags, Frequency, R1, R2, R3, R4, R5, R6, R7, R8;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string source, int index, ref DevMode mode);
}

// ---------------------------------------------------------------- Desktop icons

static class DesktopIcons
{
    // Icon positions by item path, measured from the top left corner of the whole desktop.
    public static Dictionary<string, Point> Read()
    {
        var result = new Dictionary<string, Point>();
        ForEach((view, pidl, key) =>
        {
            Point p;
            if (view.GetItemPosition(pidl, out p) == 0) result[key] = p;
        });
        return result;
    }

    // Height of a row of icons at 100% scaling. Windows changes it now and then, for example when screens turn off.
    // Windows reports the spacing for the screen with the highest scaling.
    public static float RowHeight()
    {
        Point spacing;
        Marshal.ThrowExceptionForHR(View().GetSpacing(out spacing));
        return spacing.Y * 96f / HighestDpi();
    }

    // Moves the icons that aren't already at the wanted position. Returns how many there were.
    // They are moved in one call: one at a time, each would push away the icon already in its place.
    // Icons closer than the tolerance, in pixels, stay where they are.
    public static int Write(Dictionary<string, Point> wanted, int tolerance = 8)
    {
        var pidls = new List<IntPtr>();
        var positions = new List<Point>();
        IFolderView2 folderView = null;
        try
        {
            ForEach((view, pidl, key) =>
            {
                Point now, want;
                if (!wanted.TryGetValue(key, out want) || view.GetItemPosition(pidl, out now) != 0 || (Math.Abs(now.X - want.X) <= tolerance && Math.Abs(now.Y - want.Y) <= tolerance)) return;
                folderView = view;
                pidls.Add(ILClone(pidl));
                positions.Add(want);
            });
            if (pidls.Count > 0) // 0x80: position only, don't select
                Marshal.ThrowExceptionForHR(folderView.SelectAndPositionItems((uint)pidls.Count, pidls.ToArray(), positions.ToArray(), 0x80));
            return pidls.Count;
        }
        finally { foreach (var pidl in pidls) Marshal.FreeCoTaskMem(pidl); }
    }

    [DllImport("shell32.dll")] static extern IntPtr ILClone(IntPtr pidl);

    // Width of a column at 100% scaling. It is 76 unless the icons are large or the spacing was changed.
    public static float ColumnWidth()
    {
        Point spacing;
        Marshal.ThrowExceptionForHR(View().GetSpacing(out spacing));
        return Math.Max(32, spacing.X * 96f / HighestDpi());
    }

    static int HighestDpi()
    {
        int highest = 96;
        foreach (var s in Screen.AllScreens) highest = Math.Max(highest, Ui.DpiAt(new Point(s.Bounds.X + s.Bounds.Width / 2, s.Bounds.Y + s.Bounds.Height / 2)));
        return highest;
    }

    public static int IconSize()
    {
        int mode, size;
        Marshal.ThrowExceptionForHR(View().GetViewModeAndIconSize(out mode, out size));
        return size;
    }

    // Windows' own "Align icons to grid" and "Auto arrange icons".
    public static bool Snaps { get { return (Flags() & 4) != 0; } }
    public static bool AutoArranges { get { return (Flags() & 1) != 0; } }
    public static void SetSnaps(bool on) { Marshal.ThrowExceptionForHR(View().SetCurrentFolderFlags(4, on ? 4u : 0)); }

    static uint Flags()
    {
        uint flags;
        Marshal.ThrowExceptionForHR(View().GetCurrentFolderFlags(out flags));
        return flags;
    }

    static void ForEach(Action<IFolderView2, IntPtr, string> action)
    {
        var view = View();
        object folder;
        var iid = typeof(IShellFolder).GUID;
        Marshal.ThrowExceptionForHR(view.GetFolder(ref iid, out folder));
        int count;
        Marshal.ThrowExceptionForHR(view.ItemCount(2, out count)); // 2: all items
        for (int i = 0; i < count; i++)
        {
            IntPtr pidl;
            if (view.Item(i, out pidl) != 0) continue;
            try
            {
                var name = new StrRet();
                string key;
                if (((IShellFolder)folder).GetDisplayNameOf(pidl, 0x8000, out name) != 0) continue; // 0x8000: full path
                if (StrRetToBSTR(ref name, pidl, out key) == 0) action(view, pidl, key);
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }
    }

    static IFolderView2 View()
    {
        object location = 0, root = null; // 0: the desktop
        int window;
        var desktop = ((IShellWindows)new ShellWindows()).FindWindowSW(ref location, ref root, 8, out window, 1);
        object browser, view;
        Guid service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), iid = typeof(IShellBrowser).GUID;
        Marshal.ThrowExceptionForHR(((IServiceProviderCom)desktop).QueryService(ref service, ref iid, out browser));
        Marshal.ThrowExceptionForHR(((IShellBrowser)browser).QueryActiveShellView(out view));
        return (IFolderView2)view;
    }

    [DllImport("shlwapi.dll")] static extern int StrRetToBSTR(ref StrRet value, IntPtr pidl, [MarshalAs(UnmanagedType.BStr)] out string text);
}

// Tells whether the displays that have been primary fit the same number of icons, which one shared layout needs, and
// otherwise which scaling would make them match.
static class ScreenMatch
{
    public class Entry
    {
        public string Id, Name;
        public int Width, Height, Dpi, Used;
        public float SideBar, Bar; // room the taskbar takes at 100% scaling, next to and below or above the icons
    }

    static List<Entry> entries;

    // One display per line: id, width, height, scaling, taskbar width and height, minutes since 2020, name (tab separated).
    static string FilePath { get { return Path.Combine(Store.Folder, "QuickSwitch.screens.txt"); } }

    static void Load()
    {
        if (entries != null) return;
        var loaded = new List<Entry>();
        if (File.Exists(FilePath))
            foreach (string line in File.ReadAllLines(FilePath))
            {
                string[] f = line.Split('\t');
                var n = new int[6];
                bool ok = f.Length == 8;
                for (int i = 0; ok && i < 6; i++) ok = int.TryParse(f[i + 1], out n[i]);
                if (ok && n[2] >= 96) loaded.Add(new Entry { Id = f[0], Width = n[0], Height = n[1], Dpi = n[2], SideBar = n[3], Bar = n[4], Used = n[5], Name = f[7] });
            }
        entries = loaded;
    }

    // Notes the size, scaling and taskbar of the current primary display, and any changes to the other screens that are on.
    public static string Remember()
    {
        Load();
        DisplayInfo primary;
        var screens = IconKeeper.DesktopScreens(out primary);
        var before = string.Join("\n", Lines());
        foreach (var s in screens)
        {
            var e = entries.Find(x => x.Id == s.Id);
            if (e == null)
            {
                if (s != primary) continue;
                entries.Add(e = new Entry { Id = s.Id });
            }
            e.Name = s.Name;
            e.Width = s.Bounds.Width;
            e.Height = s.Bounds.Height;
            e.Dpi = s.Dpi;
            if (s != primary) continue;
            var area = IconGrid.Area(s, SystemInformation.VirtualScreen.Location);
            e.SideBar = (float)Math.Round((s.Bounds.Width - area.Width) * 96f / s.Dpi);
            e.Bar = (float)Math.Round((s.Bounds.Height - area.Height) * 96f / s.Dpi);
            e.Used = Math.Max(e.Used, (int)(DateTime.UtcNow - new DateTime(2020, 1, 1)).TotalMinutes / 1440 * 1440); // whole days, so it isn't saved each time
        }
        string[] lines = Lines();
        if (string.Join("\n", lines) != before) File.WriteAllLines(FilePath, lines);
        return primary.Id;
    }

    static string[] Lines()
    {
        return entries.ConvertAll(e => e.Id + "\t" + e.Width + "\t" + e.Height + "\t" + e.Dpi + "\t" + (int)e.SideBar + "\t" + (int)e.Bar + "\t" + e.Used + "\t" + e.Name).ToArray();
    }

    // One line for each other display that was primary in the last 90 days.
    public static List<string> Report()
    {
        var result = new List<string>();
        try
        {
            string id = Remember();
            var now = entries.Find(e => e.Id == id);
            float column = IconGrid.Column, row = IconGrid.Row;
            foreach (var other in entries)
                if (other != now && now.Used - other.Used < 90 * 1440) result.Add(Advice(now, other, column, row));
            if (result.Count == 0) result.Add("Switch displays once to see if they match");
        }
        catch (Exception) { result.Add("Can't compare the screens right now"); }
        return result;
    }

    public static string Advice(Entry a, Entry b, float column, float row)
    {
        // "TV  (Display 3)" is shown as "TV", unless both have the same name.
        string nameA = a.Name.Split(new[] { "  (" }, StringSplitOptions.None)[0], nameB = b.Name.Split(new[] { "  (" }, StringSplitOptions.None)[0];
        if (nameA == nameB) { nameA = a.Name; nameB = b.Name; }
        if (Grid(a, a.Dpi, column, row) == Grid(b, b.Dpi, column, row)) return nameA + " and " + nameB + " match";
        // The smallest change that makes them match, preferably on one screen only.
        int bestA = 0, bestB = 0;
        float bestCost = float.MaxValue;
        foreach (int dpiA in Scalings(a))
            foreach (int dpiB in Scalings(b))
            {
                // If both have to change, neither may change by more than half. When equal, the lower scaling wins.
                bool both = dpiA != a.Dpi && dpiB != b.Dpi;
                if (both && Math.Max(Change(a, dpiA), Change(b, dpiB)) > 0.41f) continue;
                float cost = Change(a, dpiA) + Change(b, dpiB) + (both ? 10 : 0) + (dpiA + dpiB) * 0.0001f;
                if (cost >= bestCost || Grid(a, dpiA, column, row) != Grid(b, dpiB, column, row)) continue;
                bestCost = cost;
                bestA = dpiA;
                bestB = dpiB;
            }
        if (bestA == 0) return nameA + " and " + nameB + " don't match, so each has its own layout";
        if (bestA == a.Dpi) return "Set " + nameB + " to " + Percent(bestB) + " to match " + nameA;
        if (bestB == b.Dpi) return "Set " + nameA + " to " + Percent(bestA) + " to match " + nameB;
        return "Set " + nameA + " to " + Percent(bestA) + " and " + nameB + " to " + Percent(bestB) + " to match";
    }

    // The steps Windows offers, as long as at least 720 lines of room are left, plus the current scaling.
    static List<int> Scalings(Entry e)
    {
        var result = new List<int> { e.Dpi };
        foreach (int percent in new[] { 100, 125, 150, 175, 200, 225, 250, 300, 350 })
        {
            int dpi = percent * 96 / 100;
            if (dpi != e.Dpi && Math.Min(e.Width, e.Height) * 96f / dpi >= 720) result.Add(dpi);
        }
        return result;
    }

    static float Change(Entry e, int dpi) { return Math.Abs((float)Math.Log((double)dpi / e.Dpi)); }

    static string Percent(int dpi) { return (int)Math.Round(dpi / 0.96) + "%"; }

    static Size Grid(Entry e, int dpi, float column, float row)
    {
        return IconGrid.Fit(e.Width * 96f / dpi - e.SideBar, e.Height * 96f / dpi - e.Bar, column, row);
    }
}

// Windows leaves a lot of room between desktop icons, most of all on a screen with high scaling. While this is on,
// Windows' grid is off and icons snap to rows that are only as tall as an icon with its name.
static class IconGrid
{
    // Least height of a row at 100% scaling: the icon, two lines of text and some room. Large icons are drawn smaller
    // than their size on some screens, and then Windows' own rows can be the shorter ones.
    public static float Row { get { return Math.Min(DesktopIcons.IconSize() + 2 * TextLine() + 20, Spacing().Height); } }
    public static float Column { get { return Spacing().Width; } }

    // Windows' own spacing by icon size. It can report twice the real spacing for some seconds after screens change,
    // so what was read before that is used until the screens have been the same for ten seconds.
    static readonly Dictionary<int, SizeF> known = new Dictionary<int, SizeF>();
    static string screensNow;
    static DateTime changedAt = DateTime.MinValue;

    static SizeF Spacing()
    {
        SizeF spacing;
        if (known.TryGetValue(DesktopIcons.IconSize(), out spacing)) return spacing;
        return new SizeF(DesktopIcons.ColumnWidth(), DesktopIcons.RowHeight());
    }

    static void WatchScreens()
    {
        var primary = Ui.WorkingArea(new Point(10, 10));
        string now = SystemInformation.VirtualScreen + " " + primary + " " + Ui.DpiAt(new Point(10, 10));
        if (screensNow != null && screensNow != now) changedAt = DateTime.UtcNow;
        screensNow = now;
    }

    // Height of a line of icon text at 100% scaling. Follows the text size setting in Windows.
    static float TextLine()
    {
        var font = new byte[92]; // LOGFONT, which starts with the height
        if (!SystemParametersInfoForDpi(0x1F, font.Length, font, 0, 96)) return 16;
        return Math.Max(12, Math.Abs(BitConverter.ToInt32(font, 0)) * 4 / 3f);
    }

    [DllImport("user32.dll")] static extern bool SystemParametersInfoForDpi(int action, int size, byte[] value, int flags, uint dpi);

    static readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    static Dictionary<string, Point> last = new Dictionary<string, Point>();
    static bool? enabled;

    static IconGrid() { timer.Tick += delegate { Tick(); }; }

    // Holds "on" or "off", then "windows" if Windows' own grid was on before.
    static string SettingPath { get { return Path.Combine(Store.Folder, "QuickSwitch.icongrid.txt"); } }

    static string Setting()
    {
        try { return File.Exists(SettingPath) ? File.ReadAllText(SettingPath).Trim() : "off"; }
        catch (Exception) { return "off"; }
    }

    public static bool Enabled
    {
        get
        {
            if (enabled == null) enabled = Setting().StartsWith("on");
            return enabled.Value;
        }
    }

    public static void Start() { if (Enabled) Listen(true); }

    // Turns Windows' own grid back on if it was on before ours, for when QuickSwitch is removed.
    public static void GiveBack()
    {
        try { if (Enabled && Setting().EndsWith("windows")) DesktopIcons.SetSnaps(true); }
        catch (Exception) { }
    }

    public static void SetEnabled(bool on)
    {
        if (on)
        {
            float row = DesktopIcons.RowHeight();
            bool snaps = DesktopIcons.Snaps;
            DesktopIcons.SetSnaps(false);
            File.WriteAllText(SettingPath, snaps ? "on windows" : "on");
            enabled = true;
            Tidy(row); // each icon keeps its column and row number
            Listen(true);
        }
        else
        {
            Listen(false);
            bool snaps = Setting().EndsWith("windows");
            File.WriteAllText(SettingPath, "off");
            enabled = false;
            if (snaps) DesktopIcons.SetSnaps(true);
        }
    }

    // The part of a screen that isn't covered by the taskbar.
    public static Rectangle Area(DisplayInfo s, Point origin)
    {
        var area = Ui.WorkingArea(new Point(s.Bounds.X + origin.X + s.Bounds.Width / 2, s.Bounds.Y + origin.Y + s.Bounds.Height / 2));
        area.Offset(-origin.X, -origin.Y);
        return area;
    }

    // Columns and rows that fit on a screen.
    public static Size Size(DisplayInfo s, Point origin)
    {
        var area = Area(s, origin);
        return Fit(area.Width * 96f / s.Dpi, area.Height * 96f / s.Dpi, Column, Row);
    }

    // The same for a width and height at 100% scaling.
    public static Size Fit(float width, float height, float column, float row)
    {
        return new Size(Math.Max(1, (int)((width - 14) / column)), Math.Max(1, (int)((height - 2) / row)));
    }

    // Windows reports what happens on the desktop, so nothing runs while the desktop isn't used. The timer only
    // runs for a moment after something has happened.
    delegate void EventProc(IntPtr hook, uint what, IntPtr window, int part, int child, uint thread, uint time);
    static readonly EventProc onEvent = OnEvent; // kept here so it isn't cleaned up while Windows uses it
    static IntPtr hook;
    static uint hookedThread;
    static bool listening;

    static void Listen(bool on)
    {
        if (on == listening) return;
        listening = on;
        if (on)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnScreensChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnSettingChanged;
            Hook();
            CheckIn(1000);
        }
        else
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnScreensChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnSettingChanged;
            timer.Stop();
            if (hook != IntPtr.Zero) UnhookWinEvent(hook);
            hook = IntPtr.Zero;
            hookedThread = 0;
        }
    }

    // Explorer has restarted, so the desktop is a new window.
    public static void OnNewDesktop() { if (listening) { Hook(); changedAt = DateTime.UtcNow; CheckIn(2000); } }

    // Listens to the desktop only.
    static void Hook()
    {
        uint process, thread = GetWindowThreadProcessId(GetShellWindow(), out process);
        if (thread == hookedThread || thread == 0) return;
        if (hook != IntPtr.Zero) UnhookWinEvent(hook);
        hook = SetWinEventHook(MenuClosed, LocationChange, IntPtr.Zero, onEvent, process, thread, 0);
        hookedThread = thread;
    }

    static void CheckIn(int milliseconds)
    {
        timer.Stop();
        timer.Interval = milliseconds;
        timer.Start();
    }

    static void OnScreensChanged(object sender, EventArgs e)
    {
        WatchScreens();
        if (!dropping) CheckIn(2000);
    }

    // For example the taskbar moving, which changes the room for icons.
    static void OnSettingChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category == Microsoft.Win32.UserPreferenceCategory.Desktop || e.Category == Microsoft.Win32.UserPreferenceCategory.Window) OnScreensChanged(null, null);
    }

    const uint MenuClosed = 7, CaptureStart = 8, CaptureEnd = 9, Create = 0x8000, Reorder = 0x8004, LocationChange = 0x800B;
    static Point hover, pressedAt, draggedTo; // the mouse before the button went down, then, and when last seen down
    static bool pressed, dropping, snapped, reading;
    static int droppedAt;

    static void OnEvent(IntPtr source, uint what, IntPtr window, int part, int child, uint thread, uint time)
    {
        if (what == LocationChange)
        {
            if (part != -9) return; // -9: the mouse moved, over the desktop
            var mouse = Cursor.Position;
            if ((GetAsyncKeyState(1) | GetAsyncKeyState(2)) >= 0) { hover = mouse; return; }
            if (!pressed) pressedAt = hover;
            pressed = true;
            draggedTo = mouse;
        }
        else if (what == CaptureStart)
        {
            // The button went down on the desktop. Another program can have moved icons since the last check, so note
            // where they are now, to know how far they get dragged.
            if (reading || !HasClass(window, "SysListView32")) return;
            pressed = false;
            if (IconKeeper.Busy) return;
            if (dropping)
            {
                dropping = false;
                CheckIn(1000);
            }
            reading = true;
            try { last = DesktopIcons.Read(); }
            catch (Exception) { }
            finally { reading = false; }
        }
        else if (what == CaptureEnd)
        {
            if (!HasClass(window, "CLIPBRDWNDCLASS")) return; // this window has the mouse while icons are dragged
            if (!pressed)
            {
                // The drag was so quick that its start wasn't seen.
                pressedAt = new Point(-32000, -32000);
                draggedTo = Cursor.Position;
            }
            pressed = false;
            drag = new Point(draggedTo.X - pressedAt.X, draggedTo.Y - pressedAt.Y);
            dropping = true;
            snapped = false;
            droppedAt = Environment.TickCount;
            CheckIn(10);
        }
        else if (!dropping && (what == MenuClosed || (what == Create || what == Reorder) && HasClass(window, "SysListView32"))) CheckIn(500); // sorted or a new icon
    }

    static bool HasClass(IntPtr window, string name)
    {
        var found = new StringBuilder(64);
        GetClassName(window, found, found.Capacity);
        return found.ToString() == name;
    }

    static void Tick()
    {
        WatchScreens();
        if (dropping)
        {
            // Snap as soon as Windows has put the icons where they were dropped, so it doesn't show as a second jump.
            int waited = Environment.TickCount - droppedAt;
            if (waited < (snapped && !IconKeeper.Busy ? 500 : 2000))
            {
                if (waited > 500 && timer.Interval < 100) timer.Interval = 100;
                if (IconKeeper.Busy) return;
                try
                {
                    var icons = DesktopIcons.Read();
                    if (HaveMoved(icons)) { Tidy(0, icons); snapped = true; }
                }
                catch (Exception) { }
                return;
            }
            dropping = false;
        }
        drag = Point.Empty;
        timer.Stop();
        bool later = IconKeeper.Busy || GetAsyncKeyState(1) < 0;
        // Shortly after the screens change, look again: Windows and IconKeeper are still moving icons.
        if (later || (DateTime.UtcNow - changedAt).TotalSeconds < 15) CheckIn(2000);
        if (later) return;
        try
        {
            Hook();
            Tidy(0);
            // Not just after the screens changed, because Windows can have mixed up the icons.
            if ((DateTime.UtcNow - changedAt).TotalSeconds >= 15) IconKeeper.OnDesktopChanged();
        }
        catch (Exception) { } // the desktop can be unavailable for a moment, for example while Explorer restarts
    }

    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, EventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int size);

    static bool HaveMoved(Dictionary<string, Point> icons)
    {
        foreach (var icon in icons)
        {
            Point before;
            if (last.TryGetValue(icon.Key, out before) && before != icon.Value) return true;
        }
        return false;
    }

    // Icons that Windows didn't put exactly where asked, and where they ended up. They are left there.
    static readonly Dictionary<string, Point> refused = new Dictionary<string, Point>();

    static Point drag; // how far the mouse has just dragged

    // Moves icons that are off the grid to the nearest free spot. oldRow is the row height they are lined up with now, or 0 for ours.
    static void Tidy(float oldRow, Dictionary<string, Point> icons = null)
    {
        if (DesktopIcons.AutoArranges) return;
        int size = DesktopIcons.IconSize();
        if ((DateTime.UtcNow - changedAt).TotalSeconds > 10) known[size] = new SizeF(DesktopIcons.ColumnWidth(), DesktopIcons.RowHeight());
        else if (!known.ContainsKey(size)) return;
        if (DesktopIcons.Snaps) DesktopIcons.SetSnaps(false);
        float column = Column;
        DisplayInfo primary;
        var screens = IconKeeper.DesktopScreens(out primary);
        var origin = SystemInformation.VirtualScreen.Location;
        if (icons == null) icons = DesktopIcons.Read();
        if (dropping) UndoDetours(icons, screens, origin, column);
        var moves = new Dictionary<string, Point>();
        foreach (var s in screens)
        {
            var area = Area(s, origin);
            float scale = s.Dpi / 96f, room = area.Height / scale - 2;
            var fits = Size(s, origin);
            int rows = fits.Height, columns = fits.Width;
            float row = room / rows;
            var taken = new HashSet<Point>();
            var loose = new List<KeyValuePair<string, PointF>>();
            // Icons that haven't moved keep their spot, so that one dropped on top of another gives way.
            foreach (bool moved in new[] { false, true })
                foreach (var icon in icons)
                {
                    Point before, stuck;
                    if (!s.Bounds.Contains(icon.Value) || moved == (last.TryGetValue(icon.Key, out before) && before == icon.Value)) continue;
                    var at = new PointF(((icon.Value.X - area.X) / scale - 14) / column, ((icon.Value.Y - area.Y - 2) / scale) / (oldRow > 0 ? oldRow : row));
                    var spot = new Point((int)Math.Round(at.X), (int)Math.Round(at.Y));
                    var exact = ToPixels(area, scale, spot, column, row);
                    if ((refused.TryGetValue(icon.Key, out stuck) && stuck == icon.Value || Math.Abs(exact.X - icon.Value.X) <= 1 && Math.Abs(exact.Y - icon.Value.Y) <= 1) && spot.X >= 0 && spot.X < columns && spot.Y >= 0 && spot.Y < rows && taken.Add(spot)) continue;
                    loose.Add(new KeyValuePair<string, PointF>(icon.Key, at));
                }
            foreach (var icon in loose)
            {
                var best = new Point(-1, 0);
                float bestDistance = float.MaxValue;
                for (int c = 0; c < columns; c++)
                    for (int r = 0; r < rows; r++)
                    {
                        float x = (c - icon.Value.X) * column, y = (r - icon.Value.Y) * row, distance = x * x + y * y;
                        if (distance >= bestDistance || taken.Contains(new Point(c, r))) continue;
                        best = new Point(c, r);
                        bestDistance = distance;
                    }
                if (best.X < 0) continue; // the screen is full
                taken.Add(best);
                moves[icon.Key] = ToPixels(area, scale, best, column, row);
            }
        }
        if (moves.Count > 0)
        {
            DesktopIcons.Write(moves, 0);
            icons = DesktopIcons.Read();
            foreach (var move in moves)
            {
                Point now;
                if (!icons.TryGetValue(move.Key, out now)) continue;
                if (Math.Abs(now.X - move.Value.X) <= 1 && Math.Abs(now.Y - move.Value.Y) <= 1) refused.Remove(move.Key);
                else refused[move.Key] = now;
            }
        }
        last = icons;
    }

    // Windows moves a dropped icon elsewhere if its own taller rows don't fit there or it is partly past the edge, even
    // by a whole row. Changes such icons to where they were let go.
    static void UndoDetours(Dictionary<string, Point> icons, List<DisplayInfo> screens, Point origin, float column)
    {
        var release = new Point(draggedTo.X - origin.X, draggedTo.Y - origin.Y);
        var press = new Point(pressedAt.X - origin.X, pressedAt.Y - origin.Y);
        var target = screens.Find(d => d.Bounds.Contains(release));
        if (target == null) return;
        float scale = target.Dpi / 96f, height = Row;
        var moved = new List<string>();
        string under = null; // the icon that is under the mouse, so Windows put it where it was let go
        bool pressKnown = false; // quick drags can start before Windows reports where
        foreach (var icon in icons)
        {
            Point before;
            if (!last.TryGetValue(icon.Key, out before) || before == icon.Value) continue;
            moved.Add(icon.Key);
            if (Covers(icon.Value, release, scale, column, height)) under = icon.Key;
            var from = screens.Find(d => d.Bounds.Contains(before));
            if (from != null && Covers(before, press, from.Dpi / 96f, column, height)) pressKnown = true;
        }
        if (moved.Count == 0) return;
        Point way; // how far the icons were dragged
        if (under != null)
        {
            way = new Point(icons[under].X - last[under].X, icons[under].Y - last[under].Y);
            // Near the bottom Windows can move an icon up and still leave it under the mouse.
            bool atBottom = icons[under].Y + (Spacing().Height + 4) * scale >= Area(target, origin).Bottom;
            if (atBottom && pressKnown && drag.Y > way.Y) way.Y = drag.Y;
        }
        else if (pressKnown) way = drag;
        else if (moved.Count == 1) way = new Point(release.X - (int)(column / 2 * scale) - last[moved[0]].X, release.Y - (int)(DesktopIcons.IconSize() / 2 * scale) - last[moved[0]].Y);
        else return;
        foreach (string key in moved)
        {
            var now = icons[key];
            var dropped = new Point(last[key].X + way.X, last[key].Y + way.Y);
            if (Math.Abs(dropped.X - now.X) <= 20 * scale && Math.Abs(dropped.Y - now.Y) <= 20 * scale) continue;
            var b = target.Bounds;
            icons[key] = new Point(Math.Max(b.X, Math.Min(b.Right - 1, dropped.X)), Math.Max(b.Y, Math.Min(b.Bottom - 1, dropped.Y)));
        }
    }

    static bool Covers(Point icon, Point mouse, float scale, float width, float height)
    {
        return mouse.X >= icon.X && mouse.X < icon.X + width * scale && mouse.Y >= icon.Y && mouse.Y < icon.Y + height * scale;
    }

    static Point ToPixels(Rectangle area, float scale, Point spot, float column, float row)
    {
        return new Point(area.X + (int)Math.Round((14 + column * spot.X) * scale), area.Y + 2 + (int)Math.Round(row * spot.Y * scale));
    }

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
}

// Windows rearranges the desktop icons when the primary display changes, and can leave them on the wrong
// screens. This puts them back after a switch. The primary displays share one layout if
// their grids match and the user wants that; otherwise each keeps its own.
static class IconKeeper
{
    static readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };
    static Dictionary<string, Dictionary<string, Point>> layouts; // each primary display has its own
    class LayoutInfo { public float Row; public int Used; } // the row height it was saved with, and when (minutes since 2020)
    static Dictionary<string, LayoutInfo> infos = new Dictionary<string, LayoutInfo>();
    static int ticks, quietTicks;
    // A place on a screen: pixels from the left at 100% scaling, and the row counted from the top.
    class Place
    {
        public readonly string Display;
        public readonly float X, Row;
        public Place(string display, float x, float row) { Display = display; X = x; Row = row; }
    }

    static Dictionary<string, Place> leaving; // where the icons were before the switch, and the primary display then
    static string leavingId;
    static Size leavingGrid;
    static Dictionary<string, Point> wanted;  // where they belong now; worked out just after the switch
    static Dictionary<string, Place> wantedPlaces;
    static string wantedId;
    static Size wantedGrid;
    // Icons that don't fit now, because their screen is off or shows fewer rows.
    class Guest { public Place Home, Spot; } // where it belongs, and the free spot it has for now
    static Dictionary<string, Guest> away = new Dictionary<string, Guest>();

    static IconKeeper() { timer.Tick += delegate { Restore(); }; }

    public static bool Busy { get { return timer.Enabled; } }

    public static List<DisplayInfo> DesktopScreens(out DisplayInfo primary)
    {
        // Icon positions count from the corner of the whole desktop, so measure the screens the same way.
        var screens = Displays.List();
        primary = screens.Find(d => d.IsPrimary);
        int left = int.MaxValue, top = int.MaxValue;
        foreach (var s in screens) { left = Math.Min(left, s.Bounds.X); top = Math.Min(top, s.Bounds.Y); }
        foreach (var s in screens)
        {
            s.Dpi = Ui.DpiAt(new Point(s.Bounds.X + s.Bounds.Width / 2, s.Bounds.Y + s.Bounds.Height / 2));
            s.Bounds.Offset(-left, -top);
        }
        return screens;
    }

    static Dictionary<string, Place> Locate(Dictionary<string, Point> icons, List<DisplayInfo> screens, float row)
    {
        var result = new Dictionary<string, Place>();
        foreach (var icon in icons)
        {
            var s = screens.Find(d => d.Bounds.Contains(icon.Value));
            if (s != null) result[icon.Key] = new Place(s.Id, (icon.Value.X - s.Bounds.X) * 96f / s.Dpi, (icon.Value.Y - s.Bounds.Y - 2) * 96f / s.Dpi / row); // rows start 2 pixels down
        }
        return result;
    }

    // Off unless the user turns it on in the menu. While off, the desktop icons are never read or moved.
    static string SettingPath { get { return Path.Combine(Store.Folder, "QuickSwitch.keepicons.txt"); } }

    public static bool Enabled
    {
        get
        {
            try { return File.Exists(SettingPath) && File.ReadAllText(SettingPath).Trim() == "on"; }
            catch (Exception) { return false; }
        }
    }

    public static void SetEnabled(bool on)
    {
        File.WriteAllText(SettingPath, on ? "on" : "off");
        timer.Stop();
        wanted = null;
        leaving = null;
        if (!on) return;
        // Start from how the desktop looks now, not from layouts saved before it was turned off.
        layouts = new Dictionary<string, Dictionary<string, Point>>();
        infos.Clear();
        away.Clear();
        Save();
    }

    // Icon problems must never stop the display from switching, so errors here are ignored.
    public static void BeforeSwitch()
    {
        if (!Enabled) return;
        if (timer.Enabled && starting)
        {
            timer.Stop();
            try { if (wanted != null) DesktopIcons.Write(wanted); }
            catch (Exception) { }
        }
        else if (timer.Enabled)
        {
            // A quick second switch: the icons are still moving, so go by where they were meant to be.
            timer.Stop();
            if (wanted != null) { leaving = wantedPlaces; leavingId = wantedId; leavingGrid = wantedGrid; }
            return;
        }
        leaving = null;
        try
        {
            DisplayInfo primary;
            var places = SaveLayout(out primary);
            leavingId = primary.Id;
            leavingGrid = IconGrid.Size(primary, SystemInformation.VirtualScreen.Location);
            leaving = places;
        }
        catch (Exception) { }
    }

    // After something has changed on the desktop.
    public static void OnDesktopChanged()
    {
        DisplayInfo primary;
        if (Enabled && !Busy) SaveLayout(out primary);
    }

    // Before the program closes or Windows shuts down.
    public static void OnExit()
    {
        // On a thread of its own, because Explorer can't be asked anything while Windows waits for an answer about shutting down.
        var save = new Thread(delegate()
        {
            try { OnDesktopChanged(); }
            catch (Exception) { } // Explorer can already be closed
        });
        save.SetApartmentState(ApartmentState.STA);
        save.IsBackground = true;
        save.Start();
        save.Join(2000);
    }

    // Reads where the icons are, and saves it if that has changed. Returns the places the icons belong.
    static Dictionary<string, Place> SaveLayout(out DisplayInfo primary)
    {
        Load();
        var icons = DesktopIcons.Read();
        var screens = DesktopScreens(out primary);
        float row = IconGrid.Enabled ? IconGrid.Row : DesktopIcons.RowHeight();
        var places = Locate(icons, screens, row);
        foreach (var icon in away)
        {
            // Only send it home if it is still where we put it; otherwise the user has moved it.
            Place now;
            var spot = icon.Value.Spot;
            if (places.TryGetValue(icon.Key, out now) && now.Display == spot.Display && Math.Abs(now.X - spot.X) < 10 && Math.Abs(now.Row - spot.Row) < 0.3f)
                places[icon.Key] = icon.Value.Home;
        }
        ScreenMatch.Remember();
        string setup = CurrentSetup();
        Dictionary<string, Point> saved;
        LayoutInfo info;
        bool same = layouts.TryGetValue(setup, out saved) && SamePlaces(saved, icons) && infos.TryGetValue(setup, out info) && Math.Abs(info.Row - row) < 0.01f;
        // The one used last counts when the screens have been arranged in different ways.
        if (same)
            foreach (var other in infos)
                if (other.Key != setup && other.Key.StartsWith(primary.Id + "|") && other.Value.Used >= infos[setup].Used) same = false;
        if (same) return places;
        layouts[setup] = icons;
        infos[setup] = new LayoutInfo { Row = row, Used = (int)(DateTime.UtcNow - new DateTime(2020, 1, 1)).TotalMinutes };
        Save();
        return places;
    }

    static bool SamePlaces(Dictionary<string, Point> one, Dictionary<string, Point> other)
    {
        if (one.Count != other.Count) return false;
        foreach (var icon in one)
        {
            Point p;
            if (!other.TryGetValue(icon.Key, out p) || p != icon.Value) return false;
        }
        return true;
    }

    // Whether to put the icons back when Windows starts. Off unless turned on.
    static string StartupPath { get { return Path.Combine(Store.Folder, "QuickSwitch.starticons.txt"); } }

    public static bool AtStartup
    {
        get
        {
            try { return File.Exists(StartupPath) && File.ReadAllText(StartupPath).Trim() == "on"; }
            catch (Exception) { return false; }
        }
        set { File.WriteAllText(StartupPath, value ? "on" : "off"); }
    }

    static bool starting; // putting icons back after Windows has started, not after a switch

    // Puts the icons back if Windows has just started. Not when QuickSwitch is started later, because the icons can
    // have been moved on purpose while it was closed.
    public static void Start(bool always)
    {
        if (!Enabled || !AtStartup || !always && !JustSignedIn()) return;
        AfterSwitch();
        starting = true;
    }

    static bool JustSignedIn()
    {
        try
        {
            uint process;
            GetWindowThreadProcessId(GetShellWindow(), out process);
            using (var explorer = System.Diagnostics.Process.GetProcessById((int)process)) return DateTime.Now - explorer.StartTime < TimeSpan.FromMinutes(3);
        }
        catch (Exception) { return true; } // the desktop isn't there yet
    }

    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    // Only the exact layout saved for these screens, or nothing.
    static Dictionary<string, Point> FindSaved()
    {
        Load();
        Dictionary<string, Point> saved;
        return layouts.TryGetValue(CurrentSetup(), out saved) ? saved : null;
    }

    public static void AfterSwitch()
    {
        if (!Enabled) return;
        starting = false;
        wanted = null;
        ticks = quietTicks = 0;
        settled = clicked = false;
        GetAsyncKeyState(1); // forget earlier clicks
        timer.Start();
    }

    static bool settled, clicked;

    static bool DesktopIsInFront() { return IsDesktop(GetForegroundWindow()); }

    // Whether a window is the desktop or part of it.
    public static bool IsDesktop(IntPtr window)
    {
        var name = new System.Text.StringBuilder(64);
        GetClassName(GetAncestor(window, 2), name, name.Capacity); // 2: the outermost window
        return name.ToString() == "Progman" || name.ToString() == "WorkerW";
    }

    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, int which);

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int size);

    // Runs twice a second until the icons have stayed in place for two seconds, because Windows
    // keeps moving them for a moment after the switch. Gives up after ten seconds, or 30 when Windows starts.
    static void Restore()
    {
        int most = starting ? 60 : 20;
        try
        {
            // Never work against the user: wait while the mouse button is down, and once the icons have been put
            // back (or after three seconds), a click on the desktop ends it, so that dragged icons stay.
            short button = GetAsyncKeyState(1);
            if (button < 0) { clicked = true; return; }
            if ((button & 1) != 0) clicked = true;
            if (clicked && (settled || ticks >= 6) && DesktopIsInFront()) { timer.Stop(); return; }
            clicked = false;
            if (++ticks > most) { timer.Stop(); return; }
            // Worked out again each time, because the row height can still change while Windows rearranges things.
            wanted = starting ? FindSaved() : FindWanted();
            if (wanted == null)
            {
                // Nothing known about these screens yet. When Windows starts, some may still be turning on.
                if (!starting || ticks > 20) timer.Stop();
                return;
            }
            // Windows' own grid can put icons a few pixels from the requested position.
            quietTicks = DesktopIcons.Write(wanted, IconGrid.Enabled ? 1 : 8) == 0 ? quietTicks + 1 : 0;
            if (quietTicks > 0) settled = true;
            if (quietTicks >= (starting ? 10 : 4)) timer.Stop();
        }
        catch (Exception) { if (ticks > most) timer.Stop(); }
    }

    // One layout for both primary displays, when their grids have the same number of columns and rows. On unless turned off.
    static string SamePath { get { return Path.Combine(Store.Folder, "QuickSwitch.sameicons.txt"); } }

    public static bool SameOnBoth
    {
        get
        {
            try { return !File.Exists(SamePath) || File.ReadAllText(SamePath).Trim() != "off"; }
            catch (Exception) { return true; }
        }
        set { File.WriteAllText(SamePath, value ? "on" : "off"); }
    }

    // Moves the icons on one screen to the same spots on the other and the other way around, so they can't end up on top of each other.
    static Dictionary<string, Place> TradePlaces(Dictionary<string, Place> places, string one, string other)
    {
        var result = new Dictionary<string, Place>();
        foreach (var icon in places)
        {
            var p = icon.Value;
            result[icon.Key] = new Place(p.Display == one ? other : p.Display == other ? one : p.Display, p.X, p.Row);
        }
        return result;
    }

    // Otherwise each primary display has its own layout. If the primary display stays the same, the icons stay where they were.
    static Dictionary<string, Point> FindWanted()
    {
        Load();
        DisplayInfo to;
        var screens = DesktopScreens(out to);
        wantedId = to.Id;
        wantedGrid = IconGrid.Size(to, SystemInformation.VirtualScreen.Location);
        Dictionary<string, Place> from;
        if (leaving != null && leavingId == to.Id) from = leaving;
        else if (leaving != null && SameOnBoth && IconGrid.Enabled && leavingGrid == wantedGrid) from = TradePlaces(leaving, leavingId, to.Id);
        else from = SavedPlaces(to, screens);
        if (from == null) return null;
        float row = IconGrid.Enabled ? IconGrid.Row : DesktopIcons.RowHeight();
        var result = new Dictionary<string, Point>();
        var places = new Dictionary<string, Place>(from);
        var nowAway = new Dictionary<string, Guest>();
        var taken = new HashSet<Point>(); // columns and rows in use on the primary display
        float column = IconGrid.Enabled ? IconGrid.Column : DesktopIcons.ColumnWidth();
        int iconSize = DesktopIcons.IconSize();
        var origin = SystemInformation.VirtualScreen.Location;
        foreach (var icon in from)
        {
            var place = icon.Value;
            var s = screens.Find(d => d.Id == place.Display);
            // It fits if the icon itself is above the taskbar.
            if (s == null || place.Row * row + iconSize > RoomForRows(s, origin)) { nowAway[icon.Key] = new Guest { Home = place }; continue; }
            var p = ToPixels(s, place, row);
            if (!s.Bounds.Contains(p)) { nowAway[icon.Key] = new Guest { Home = place }; continue; }
            result[icon.Key] = p;
            if (s == to) taken.Add(new Point((int)Math.Round((place.X - 14) / column), (int)Math.Round(place.Row)));
        }
        // Icons that are new since this layout was saved go in the first free spots.
        var added = new List<string>();
        if (leaving != null)
            foreach (string key in leaving.Keys)
                if (!from.ContainsKey(key)) { added.Add(key); nowAway[key] = new Guest { Home = new Place(to.Id, 14, 0) }; }
        // Give the ones that don't fit the free spot nearest to where they belong on the primary display.
        int lines = Math.Max(1, (int)(RoomForRows(to, origin) / row + 0.5f));
        int columns = Math.Max(1, (int)((to.Bounds.Width * 96f / to.Dpi - 14) / column));
        foreach (var guest in nowAway)
        {
            var home = guest.Value.Home;
            float homeColumn = home.Display == to.Id ? (home.X - 14) / column : 0, homeLine = home.Display == to.Id ? home.Row : 0;
            var best = new Point(columns - 1, lines - 1); // if every spot is in use
            float bestDistance = float.MaxValue;
            for (int c = 0; c < columns; c++)
                for (int l = 0; l < lines; l++)
                {
                    float distance = (c - homeColumn) * (c - homeColumn) + (l - homeLine) * (l - homeLine);
                    if (distance >= bestDistance || taken.Contains(new Point(c, l))) continue;
                    best = new Point(c, l);
                    bestDistance = distance;
                }
            taken.Add(best);
            guest.Value.Spot = new Place(to.Id, 14 + column * best.X, best.Y);
            result[guest.Key] = ToPixels(to, guest.Value.Spot, row);
        }
        foreach (string key in added) { places[key] = nowAway[key].Spot; nowAway.Remove(key); }
        wantedPlaces = places;
        ScreenMatch.Remember();
        bool changed = away.Count > 0 || nowAway.Count > 0;
        away = nowAway;
        if (changed) Save();
        return result;
    }

    // The layout saved for this primary display: for exactly these screens, or else the latest one.
    static Dictionary<string, Place> SavedPlaces(DisplayInfo primary, List<DisplayInfo> screens)
    {
        string setup = CurrentSetup(), best = null;
        if (layouts.ContainsKey(setup)) best = setup;
        else
            foreach (string key in layouts.Keys)
                if (key.StartsWith(primary.Id + "|" + primary.Dpi + "|") && (best == null || Info(key).Used > Info(best).Used)) best = key;
        if (best == null) return null;
        // Positions count from the corner of the desktop, which is elsewhere when other screens are on.
        string[] corner = best.Substring(best.LastIndexOf('|') + 1).Split(',');
        var now = SystemInformation.VirtualScreen;
        int moveX = int.Parse(corner[0]) - now.X, moveY = int.Parse(corner[1]) - now.Y;
        var icons = new Dictionary<string, Point>();
        foreach (var icon in layouts[best]) icons[icon.Key] = new Point(icon.Value.X + moveX, icon.Value.Y + moveY);
        return Locate(icons, screens, Info(best).Row);
    }

    static LayoutInfo Info(string setup)
    {
        LayoutInfo info;
        return infos.TryGetValue(setup, out info) ? info : new LayoutInfo { Row = setup.Contains("|96|") ? 100 : 120 };
    }

    static Point ToPixels(DisplayInfo s, Place place, float row)
    {
        return new Point(s.Bounds.X + (int)Math.Round(place.X * s.Dpi / 96), s.Bounds.Y + 2 + (int)Math.Round(place.Row * row * s.Dpi / 96));
    }

    // Height above the taskbar, at 100% scaling.
    public static float RoomForRows(DisplayInfo s, Point origin)
    {
        var area = Ui.WorkingArea(new Point(s.Bounds.X + origin.X + s.Bounds.Width / 2, s.Bounds.Y + origin.Y + s.Bounds.Height / 2));
        return (area.Bottom - s.Bounds.Y - origin.Y) * 96f / s.Dpi;
    }

    // The primary display, plus its scaling and the size and position of the desktop around it, so that positions
    // saved with a screen turned off aren't used when it is on.
    static string CurrentSetup()
    {
        DisplayInfo primary;
        DesktopScreens(out primary);
        var all = SystemInformation.VirtualScreen;
        return primary.Id + "|" + primary.Dpi + "|" + all.X + "," + all.Y + "," + all.Width + "," + all.Height;
    }

    // Kept next to the exe. One icon per line: setup, x, y, item path (tab separated).
    static string FilePath { get { return Path.Combine(Store.Folder, "QuickSwitch.icons.txt"); } }

    static void Load()
    {
        if (layouts != null) return;
        var loaded = new Dictionary<string, Dictionary<string, Point>>();
        if (File.Exists(FilePath))
            foreach (string line in File.ReadAllLines(FilePath))
            {
                string[] f = line.Split('\t');
                int x, y;
                if (f.Length != 4 || !int.TryParse(f[1], out x) || !int.TryParse(f[2], out y)) continue;
                if (f[0].StartsWith(InfoPrefix)) { infos[f[0].Substring(InfoPrefix.Length)] = new LayoutInfo { Row = x / 100f, Used = y }; continue; }
                if (f[0].StartsWith(AwayPrefix))
                {
                    string[] a = f[0].Substring(AwayPrefix.Length).Split('|'); // home screen, then the screen, x and row of the spot
                    int spotX, spotRow;
                    if (a.Length == 4 && int.TryParse(a[2], out spotX) && int.TryParse(a[3], out spotRow))
                        away[f[3]] = new Guest { Home = new Place(a[0], x, y / 100f), Spot = new Place(a[1], spotX, spotRow / 100f) };
                    continue;
                }
                if (!loaded.ContainsKey(f[0])) loaded[f[0]] = new Dictionary<string, Point>();
                loaded[f[0]][f[3]] = new Point(x, y);
            }
        layouts = loaded;
    }

    static void Save()
    {
        var lines = new List<string>();
        foreach (var setup in layouts)
            foreach (var icon in setup.Value)
                lines.Add(setup.Key + "\t" + icon.Value.X + "\t" + icon.Value.Y + "\t" + icon.Key);
        foreach (var info in infos) lines.Add(InfoPrefix + info.Key + "\t" + (int)Math.Round(info.Value.Row * 100) + "\t" + info.Value.Used + "\t-");
        foreach (var icon in away)
        {
            Place home = icon.Value.Home, spot = icon.Value.Spot;
            lines.Add(AwayPrefix + home.Display + "|" + spot.Display + "|" + (int)Math.Round(spot.X) + "|" + (int)Math.Round(spot.Row * 100)
                + "\t" + (int)Math.Round(home.X) + "\t" + (int)Math.Round(home.Row * 100) + "\t" + icon.Key);
        }
        File.WriteAllLines(FilePath, lines.ToArray());
    }

    const string AwayPrefix = "away:", InfoPrefix = "info:";
}

[StructLayout(LayoutKind.Explicit, Size = 272)] struct StrRet { [FieldOffset(0)] public uint Type; [FieldOffset(8)] public IntPtr Data; }

[ComImport, Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")] class ShellWindows { }

// In the interfaces below, the Unused methods only hold earlier slots in the method table.
[ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
interface IShellWindows
{
    void Unused1(); void Unused2(); void Unused3(); void Unused4(); void Unused5(); void Unused6(); void Unused7(); void Unused8();
    [return: MarshalAs(UnmanagedType.IDispatch)]
    object FindWindowSW([In] ref object location, [In] ref object root, int windowClass, out int window, int options);
}

[ComImport, Guid("6d5140c1-7436-11ce-8034-00aa006009fa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IServiceProviderCom
{
    [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object result);
}

[ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IShellBrowser
{
    void Unused1(); void Unused2(); void Unused3(); void Unused4(); void Unused5(); void Unused6();
    void Unused7(); void Unused8(); void Unused9(); void Unused10(); void Unused11(); void Unused12();
    [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object view);
}

[ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IShellFolder
{
    void Unused1(); void Unused2(); void Unused3(); void Unused4(); void Unused5(); void Unused6(); void Unused7(); void Unused8();
    [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, out StrRet name);
}

[ComImport, Guid("1af3a467-214f-4298-908e-06b03e0b39f9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IFolderView2
{
    void Unused1(); void Unused2();
    [PreserveSig] int GetFolder(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object folder);
    [PreserveSig] int Item(int index, out IntPtr pidl);
    [PreserveSig] int ItemCount(uint flags, out int count);
    void Unused6(); void Unused7(); void Unused8();
    [PreserveSig] int GetItemPosition(IntPtr pidl, out Point position);
    [PreserveSig] int GetSpacing(out Point spacing);
    void Unused11(); void Unused12(); void Unused13();
    [PreserveSig] int SelectAndPositionItems(uint count, [In, MarshalAs(UnmanagedType.LPArray)] IntPtr[] pidls, [In, MarshalAs(UnmanagedType.LPArray)] Point[] positions, uint flags);
    void Unused15(); void Unused16(); void Unused17(); void Unused18(); void Unused19(); void Unused20(); void Unused21();
    [PreserveSig] int SetCurrentFolderFlags(uint mask, uint flags);
    [PreserveSig] int GetCurrentFolderFlags(out uint flags);
    void Unused24(); void Unused25(); void Unused26(); void Unused27(); void Unused28(); void Unused29(); void Unused30(); void Unused31(); void Unused32(); void Unused33();
    [PreserveSig] int GetViewModeAndIconSize(out int mode, out int size);
}

// ---------------------------------------------------------------- Audio

enum Flow { Output = 0, Input = 1 }

class AudioInfo { public string Id, Name; public bool IsDefault; }

static class Audio
{
    public static List<AudioInfo> List(Flow flow)
    {
        var devices = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        string defaultId = DefaultId(flow, 1);
        IMMDevice device;

        IMMDeviceCollection found;
        Check(devices.EnumAudioEndpoints((int)flow, 3, out found)); // 1 = active, 2 = disabled
        uint count;
        Check(found.GetCount(out count));
        var result = new List<AudioInfo>();
        for (uint i = 0; i < count; i++)
        {
            string id;
            Check(found.Item(i, out device));
            Check(device.GetId(out id));
            int state;
            Check(device.GetState(out state));
            if (state != 1 && !SoundLock.IsLocked(id)) continue; // disabled by the user
            result.Add(new AudioInfo { Id = id, Name = Names.For(flow == Flow.Output ? "output" : "input", id, NameOf(device)), IsDefault = id == defaultId });
        }
        return result;
    }

    // Roles: 0 console, 1 multimedia, 2 communications (calls).
    // Calls follow the switch unless they were already on a separate device, such as a headset's chat channel.
    public static void SetDefault(Flow flow, string id)
    {
        SoundLock.Open(id);
        bool callsFollow = DefaultId(flow, 2) == DefaultId(flow, 1);
        SetRole(id, 0);
        SetRole(id, 1);
        if (callsFollow) SetRole(id, 2);
    }

    public static void SetRole(string id, int role)
    {
        Check(((IPolicyConfig)new PolicyConfigClient()).SetDefaultEndpoint(id, role));
    }

    public static string DefaultId(Flow flow, int role)
    {
        IMMDevice device;
        string id = null;
        if (((IMMDeviceEnumerator)new MMDeviceEnumerator()).GetDefaultAudioEndpoint((int)flow, role, out device) == 0)
            Check(device.GetId(out id));
        return id;
    }

    public static bool IsActive(string id)
    {
        IMMDevice device;
        int state;
        return ((IMMDeviceEnumerator)new MMDeviceEnumerator()).GetDevice(id, out device) == 0 && device.GetState(out state) == 0 && state == 1;
    }

    public static List<string> ActiveOutputs() { return List(Flow.Output).FindAll(d => IsActive(d.Id)).ConvertAll(d => d.Id); }

    // The same as Allow and Don't allow in Windows' sound settings.
    public static bool SetEnabled(string id, bool enabled)
    {
        return ((IPolicyConfig)new PolicyConfigClient()).SetEndpointVisibility(id, enabled ? 1 : 0) == 0;
    }

    // Whether it is the sound output of a TV or monitor (HDMI or DisplayPort).
    public static bool IsOnScreen(string id)
    {
        IMMDevice device;
        IPropertyStore store;
        if (((IMMDeviceEnumerator)new MMDeviceEnumerator()).GetDevice(id, out device) != 0 || device.OpenPropertyStore(0, out store) != 0) return false;
        var key = new PropertyKey { Format = new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), Id = 0 }; // the kind of connection
        PropVariant value;
        if (store.GetValue(ref key, out value) != 0) return false;
        return value.Type == 19 && value.Pointer.ToInt64() == 9;
    }

    static string NameOf(IMMDevice device)
    {
        IPropertyStore store;
        Check(device.OpenPropertyStore(0, out store));
        var key = new PropertyKey { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };
        PropVariant value;
        Check(store.GetValue(ref key, out value));
        try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : "Unknown device"; }
        finally { PropVariantClear(ref value); }
    }

    static void Check(int hr) { Marshal.ThrowExceptionForHR(hr); }

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);
}

[StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Format; public int Id; }
[StructLayout(LayoutKind.Sequential)] struct PropVariant { public ushort Type, R1, R2, R3; public IntPtr Pointer, Extra; }

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }
[ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] class PolicyConfigClient { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int flow, int stateMask, out IMMDeviceCollection devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
}

[ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, int state);
    [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
    [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
    [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string id);
    [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PropertyKey key);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int Item(uint index, out IMMDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int context, IntPtr args, out IntPtr result);
    [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetState(out int state);
}

[ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out PropertyKey key);
    [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
}

// Undocumented Windows interface; there is no public API for changing the default sound device.
// The Unused methods only hold the earlier slots in the interface's method table.
[ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPolicyConfig
{
    void Unused1(); void Unused2(); void Unused3(); void Unused4(); void Unused5();
    void Unused6(); void Unused7(); void Unused8(); void Unused9(); void Unused10();
    [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
}
