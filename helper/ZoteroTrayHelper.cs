// Zotero Tray Helper 2.0
// A small, dependency-free WinForms tray companion for the Zotero plugin.
//
// Design goals:
//  - Never touch Zotero's process except through the documented IPC commands.
//  - Own the tray icon, global hotkey and native window show/hide operations.
//  - Exit immediately when its Zotero process exits, so no phantom tray icons.
//  - Keep a stable exe path so Windows can remember tray-icon preferences.
//
// Build with the .NET Framework 4.x compiler (C# 5 compatible):
//   csc -target:winexe -codepage:65001 -out:ZoteroTrayHelper.exe
//       -r:System.Windows.Forms.dll -r:System.Drawing.dll
//       -win32icon:zotero_128.ico -resource:zotero_128.ico,ZoteroTray.ico
//       ZoteroTrayHelper.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Management;
using WinTimer = System.Windows.Forms.Timer;

[assembly: AssemblyTitle("Zotero Tray Helper")]
[assembly: AssemblyDescription("Tray companion for the Minimize Zotero To Tray plugin")]
[assembly: AssemblyProduct("Minimize Zotero To Tray")]
[assembly: AssemblyVersion("2.0.1.0")]
[assembly: AssemblyFileVersion("2.0.1.0")]

namespace ZoteroTray
{
	internal static class Program
	{
		[STAThread]
		private static void Main(string[] args)
		{
			Options options = Options.Parse(args);
			Logger.Init(options.LogDir, options.ZoteroPid);

			if (options.ZoteroPid <= 0)
			{
				Logger.Log("Missing or invalid --pid argument; exiting.");
				MessageBox.Show("Zotero Tray Helper requires a --pid argument.", "Zotero Tray Helper",
					MessageBoxButtons.OK, MessageBoxIcon.Error);
				return;
			}

			Application.EnableVisualStyles();
			Application.SetCompatibleTextRenderingDefault(false);

			bool createdNew;
			Mutex mutex = new Mutex(true, @"Local\ZoteroTrayHelper_" + options.ZoteroPid, out createdNew);
			if (!createdNew)
			{
				Logger.Log("A helper for this Zotero process is already running; exiting.");
				return;
			}

			try
			{
				using (TrayContext context = new TrayContext(options, mutex))
				{
					Application.Run(context);
				}
			}
			catch (Exception ex)
			{
				Logger.Log("Fatal error: " + ex);
				MessageBox.Show("Zotero Tray Helper failed to start:\n\n" + ex.Message,
					"Zotero Tray Helper", MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
		}
	}

	internal sealed class Options
	{
		public int ZoteroPid;
		public bool AutoHide;
		public string Hotkey = "";
		public string Lang = "en-US";
		public string ZoteroExe = "";
		public string DataDir = "";
		public string ProfileDir = "";
		public string LogDir = "";
		public string IpcDir = "";
		public bool ShowSync = true;
		public bool ShowLookup = true;
		public bool ShowOpenData = true;
		public string ClickMode = "toggle";
		public string PluginVersion = "";
		public int SelfTestSeconds;

		public static Options Parse(string[] args)
		{
			Options o = new Options();
			foreach (string arg in args)
			{
				if (string.IsNullOrEmpty(arg) || !arg.StartsWith("--", StringComparison.Ordinal))
				{
					continue;
				}
				int eq = arg.IndexOf('=');
				string key = (eq >= 0 ? arg.Substring(2, eq - 2) : arg.Substring(2)).ToLowerInvariant();
				string value = eq >= 0 ? arg.Substring(eq + 1) : "";
				switch (key)
				{
					case "pid":
						Int32.TryParse(value, out o.ZoteroPid);
						break;
					case "autohide":
						o.AutoHide = IsTrue(value);
						break;
					case "hotkey":
						o.Hotkey = value;
						break;
					case "lang":
						o.Lang = value;
						break;
					case "zotero-exe":
						o.ZoteroExe = value;
						break;
					case "data-dir":
						o.DataDir = value;
						break;
					case "profile-dir":
						o.ProfileDir = value;
						break;
					case "log-dir":
						o.LogDir = value;
						break;
					case "ipc-dir":
						o.IpcDir = value;
						break;
					case "show-sync":
						o.ShowSync = IsTrue(value);
						break;
					case "show-lookup":
						o.ShowLookup = IsTrue(value);
						break;
					case "show-opendata":
						o.ShowOpenData = IsTrue(value);
						break;
					case "click":
						o.ClickMode = value;
						break;
					case "version":
						o.PluginVersion = value;
						break;
					case "selftest":
						Int32.TryParse(value, out o.SelfTestSeconds);
						break;
				}
			}
			if (string.IsNullOrEmpty(o.LogDir))
			{
				o.LogDir = Path.Combine(Util.LocalAppData(), "ZoteroTray", "logs");
			}
			if (string.IsNullOrEmpty(o.IpcDir))
			{
				o.IpcDir = Path.Combine(Util.LocalAppData(), "ZoteroTray", "ipc");
			}
			if (string.IsNullOrEmpty(o.ZoteroExe))
			{
				try
				{
					o.ZoteroExe = Process.GetProcessById(o.ZoteroPid).MainModule.FileName;
				}
				catch
				{
					o.ZoteroExe = "";
				}
			}
			return o;
		}

		private static bool IsTrue(string value)
		{
			if (string.IsNullOrEmpty(value))
			{
				return false;
			}
			value = value.Trim().ToLowerInvariant();
			return value == "1" || value == "true" || value == "yes" || value == "on";
		}
	}

	internal static class Util
	{
		public static string LocalAppData()
		{
			string path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			if (string.IsNullOrEmpty(path))
			{
				path = Path.GetTempPath();
			}
			return path;
		}

		public static string Hex(byte[] bytes)
		{
			StringBuilder sb = new StringBuilder(bytes.Length * 2);
			foreach (byte b in bytes)
			{
				sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
			}
			return sb.ToString();
		}

		public static string RandomToken()
		{
			byte[] bytes = new byte[24];
			using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
			{
				rng.GetBytes(bytes);
			}
			return Hex(bytes);
		}

		public static bool IsValidHwnd(IntPtr hwnd)
		{
			return hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd);
		}

		public static string Truncate(string value, int max)
		{
			if (string.IsNullOrEmpty(value) || value.Length <= max)
			{
				return value ?? "";
			}
			return value.Substring(0, max);
		}
	}

	internal static class Logger
	{
		private static readonly object Sync = new object();
		private static string _file;
		public static string Dir = "";

		public static void Init(string dir, int pid)
		{
			try
			{
				Dir = dir;
				Directory.CreateDirectory(dir);
				_file = Path.Combine(dir, "helper-" + pid + ".log");
				RotateIfNeeded();
				Log("=== Zotero Tray Helper starting (helper pid " + Process.GetCurrentProcess().Id + ", zotero pid " + pid + ") ===");
				Log("Helper version: " + Assembly.GetExecutingAssembly().GetName().Version);
			}
			catch
			{
				_file = null;
			}
		}

		private static void RotateIfNeeded()
		{
			try
			{
				if (string.IsNullOrEmpty(_file) || !File.Exists(_file))
				{
					return;
				}
				FileInfo info = new FileInfo(_file);
				if (info.Length > 2 * 1024 * 1024)
				{
					string old = _file + ".1";
					if (File.Exists(old))
					{
						File.Delete(old);
					}
					File.Move(_file, old);
				}
			}
			catch
			{
			}
		}

		public static void Log(string message)
		{
			if (string.IsNullOrEmpty(_file))
			{
				return;
			}
			lock (Sync)
			{
				try
				{
					File.AppendAllText(_file,
						DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
						+ "  " + message + Environment.NewLine,
						new UTF8Encoding(false));
				}
				catch
				{
				}
			}
		}
	}

	internal sealed class TrayContext : ApplicationContext
	{
		private readonly Options _options;
		private readonly Mutex _mutex;
		private readonly WindowManager _windows;
		private readonly IpcServer _ipc;
		private readonly HotkeyWindow _hotkeyWindow;
		private readonly Queue<Action> _uiQueue = new Queue<Action>();
		private readonly object _uiQueueLock = new object();
		private readonly WinTimer _uiTimer;
		private readonly WinTimer _autoHideTimer;
		private readonly WinTimer _pendingTimer;
		private readonly WinTimer _selfTestTimer;

		private NotifyIcon _tray;
		private ContextMenuStrip _menu;
		private ToolStripMenuItem _showHideItem;
		private ToolStripMenuItem _restartItem;
		private ToolStripMenuItem _quitItem;
		private ToolStripMenuItem _syncItem;
		private ToolStripMenuItem _lookupItem;
		private ToolStripMenuItem _prefsItem;
		private ToolStripMenuItem _autostartItem;
		private ToolStripMenuItem _openDataItem;
		private ToolStripMenuItem _openLogItem;
		private ToolStripMenuItem _aboutItem;

		private bool _pluginConnected;
		private bool _autoHideDone;
		private DateTime _autoHideStarted;
		private bool _pendingAction;
		private string _pendingActionName = "";
		private bool _restartRequested;
		private string _zoteroCommandLine = "";
		private WinTimer _hotkeyRetryTimer;
		private int _hotkeyRetryCount;
		private string _hotkeySpec = "";
		private bool _parentExited;
		private bool _exiting;
		private bool _quitting;
		private string _tooltipOverride = "";
		private DateTime _lastClickUtc = DateTime.MinValue;

		public TrayContext(Options options, Mutex mutex)
		{
			_options = options;
			_mutex = mutex;
			_windows = new WindowManager(options.ZoteroPid);
			_ipc = new IpcServer(options, this);

			_uiTimer = new WinTimer();
			_uiTimer.Interval = 40;
			_uiTimer.Tick += delegate { DrainUiQueue(); };
			_uiTimer.Start();

			_autoHideTimer = new WinTimer();
			_autoHideTimer.Interval = 150;
			_autoHideTimer.Tick += delegate { AutoHideTick(); };

			_pendingTimer = new WinTimer();
			_pendingTimer.Interval = 30000;
			_pendingTimer.Tick += delegate { PendingActionTimedOut(); };

			_selfTestTimer = new WinTimer();
			if (options.SelfTestSeconds > 0)
			{
				_selfTestTimer.Interval = options.SelfTestSeconds * 1000;
				_selfTestTimer.Tick += delegate
				{
					_selfTestTimer.Stop();
					Logger.Log("Self-test finished; exiting.");
					ExitApplication();
				};
				_selfTestTimer.Start();
			}

			CreateTray();
			_hotkeyWindow = new HotkeyWindow();
			_hotkeyWindow.HotkeyPressed += delegate { Post(ToggleWindows); };
			RegisterHotkey(options.Hotkey);

			_ipc.PluginConnected += delegate { Post(OnPluginConnected); };
			_ipc.PluginDisconnected += delegate { Post(OnPluginDisconnected); };
			_ipc.CommandReceived += delegate(string line) { Post(delegate { HandleIpcCommand(line); }); };
			_ipc.Start();

			_zoteroCommandLine = GetZoteroCommandLine(options.ZoteroPid);
			Logger.Log("Zotero command line: " + (string.IsNullOrEmpty(_zoteroCommandLine) ? "(unavailable)" : _zoteroCommandLine));

			Thread watcher = new Thread(WatchParentProcess);
			watcher.IsBackground = true;
			watcher.Name = "Zotero parent watcher";
			watcher.Start();

			Logger.Log("Tray helper ready. Hotkey='" + options.Hotkey + "', autohide=" + options.AutoHide
				+ ", click=" + options.ClickMode + ", lang=" + options.Lang);
		}

		private string L(string zh, string en)
		{
			return _options.Lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? zh : en;
		}

		private void CreateTray()
		{
			_menu = new ContextMenuStrip();
			_menu.ShowImageMargin = false;
			_menu.ShowCheckMargin = true;
			_menu.Opening += delegate { UpdateMenu(); };

			_showHideItem = new ToolStripMenuItem();
			_showHideItem.Click += delegate { ToggleWindows(); };
			_menu.Items.Add(_showHideItem);

			_menu.Items.Add(new ToolStripSeparator());

			_restartItem = new ToolStripMenuItem(L("重启 Zotero", "Restart Zotero"));
			_restartItem.Click += delegate { RequestAction("RESTART"); };
			_menu.Items.Add(_restartItem);

			_quitItem = new ToolStripMenuItem(L("退出 Zotero", "Quit Zotero"));
			_quitItem.Click += delegate { RequestAction("QUIT"); };

			_menu.Items.Add(new ToolStripSeparator());

			_syncItem = new ToolStripMenuItem(L("立即同步", "Sync Now"));
			_syncItem.Click += delegate { SendToPlugin("SYNC"); };
			_menu.Items.Add(_syncItem);

			_lookupItem = new ToolStripMenuItem(L("按标识符添加条目…", "Add Item by Identifier…"));
			_lookupItem.Click += delegate { SendToPlugin("LOOKUP"); };
			_menu.Items.Add(_lookupItem);

			_prefsItem = new ToolStripMenuItem(L("设置…", "Preferences…"));
			_prefsItem.Click += delegate { SendToPlugin("OPEN_PREFS"); };
			_menu.Items.Add(_prefsItem);

			_menu.Items.Add(new ToolStripSeparator());

			_autostartItem = new ToolStripMenuItem(L("开机自动启动 Zotero", "Start Zotero with Windows"));
			_autostartItem.CheckOnClick = false;
			_autostartItem.Click += delegate { ToggleAutostart(); };
			_menu.Items.Add(_autostartItem);

			_openDataItem = new ToolStripMenuItem(L("打开数据文件夹", "Open Data Folder"));
			_openDataItem.Click += delegate { OpenFolder(_options.DataDir); };
			_menu.Items.Add(_openDataItem);

			_openLogItem = new ToolStripMenuItem(L("打开日志文件夹", "Open Log Folder"));
			_openLogItem.Click += delegate { OpenFolder(Logger.Dir); };
			_menu.Items.Add(_openLogItem);

			_menu.Items.Add(new ToolStripSeparator());

			_aboutItem = new ToolStripMenuItem(L("关于", "About"));
			_aboutItem.Click += delegate { ShowAbout(); };
			_menu.Items.Add(_aboutItem);

			_menu.Items.Add(new ToolStripSeparator());
			_menu.Items.Add(_quitItem);

			_tray = new NotifyIcon();
			_tray.Icon = LoadTrayIcon();
			_tray.Text = "Zotero";
			_tray.ContextMenuStrip = _menu;
			_tray.Visible = true;
			_tray.MouseClick += delegate(object sender, MouseEventArgs e)
			{
				if (e.Button != MouseButtons.Left)
				{
					return;
				}
				DateTime now = DateTime.UtcNow;
				if ((now - _lastClickUtc).TotalMilliseconds < 250)
				{
					return;
				}
				_lastClickUtc = now;
				ToggleWindows();
			};

			UpdateTrayText();
		}

		private static Icon LoadTrayIcon()
		{
			try
			{
				using (Stream stream = Assembly.GetExecutingAssembly()
					.GetManifestResourceStream("ZoteroTray.ico"))
				{
					if (stream != null)
					{
						return new Icon(stream);
					}
				}
			}
			catch (Exception ex)
			{
				Logger.Log("Could not load embedded icon: " + ex.Message);
			}
			return SystemIcons.Application;
		}

		private void UpdateMenu()
		{
			bool anyVisible = _windows.AnyVisible();
			_showHideItem.Text = anyVisible
				? L("隐藏到托盘", "Hide to Tray")
				: L("显示 Zotero", "Show Zotero");
			_showHideItem.Enabled = _windows.Count > 0;

			bool canCommand = _pluginConnected && !_pendingAction && !_parentExited;
			_restartItem.Enabled = canCommand;
			_quitItem.Enabled = canCommand;
			_syncItem.Visible = _options.ShowSync;
			_syncItem.Enabled = canCommand;
			_lookupItem.Visible = _options.ShowLookup;
			_lookupItem.Enabled = canCommand;
			_prefsItem.Enabled = canCommand;
			_openDataItem.Visible = _options.ShowOpenData;
			_autostartItem.Checked = IsAutostartEnabled();

			if (_pendingAction)
			{
				_restartItem.Text = L("正在重启…", "Restarting…");
				_quitItem.Text = L("正在退出…", "Quitting…");
			}
			else
			{
				_restartItem.Text = L("重启 Zotero", "Restart Zotero");
				_quitItem.Text = L("退出 Zotero", "Quit Zotero");
			}
		}

		private void UpdateTrayText()
		{
			if (_tray == null)
			{
				return;
			}
			string text;
			if (_parentExited || _exiting)
			{
				text = "Zotero — " + L("正在退出", "Exiting");
			}
			else if (!_pluginConnected)
			{
				text = "Zotero — " + L("未连接插件", "Plugin not connected");
			}
			else if (_windows.AnyVisible())
			{
				text = "Zotero — " + L("运行中", "Running");
			}
			else
			{
				text = "Zotero — " + L("已隐藏到托盘", "Hidden to tray");
			}
			if (!string.IsNullOrEmpty(_tooltipOverride))
			{
				text = _tooltipOverride;
			}
			try
			{
				_tray.Text = Util.Truncate(text, 63);
			}
			catch
			{
			}
		}

		private void ToggleWindows()
		{
			if (_windows.Count == 0)
			{
				_windows.DiscoverFallback();
			}
			if (_windows.Count == 0)
			{
				Logger.Log("Toggle requested but no Zotero main window is known yet.");
				UpdateTrayText();
				return;
			}
			_windows.Toggle(_options.ClickMode);
			UpdateTrayText();
		}

		private void RegisterHotkey(string spec)
		{
			_hotkeySpec = spec ?? "";
			if (string.IsNullOrWhiteSpace(_hotkeySpec))
			{
				_hotkeyWindow.Unregister();
				_hotkeyRetryCount = 0;
				if (_hotkeyRetryTimer != null)
				{
					_hotkeyRetryTimer.Stop();
				}
				Logger.Log("No global hotkey configured.");
				return;
			}

			string error;
			if (_hotkeyWindow.Register(_hotkeySpec, out error))
			{
				_hotkeyRetryCount = 0;
				if (_hotkeyRetryTimer != null)
				{
					_hotkeyRetryTimer.Stop();
				}
				Logger.Log("Registered global hotkey: " + _hotkeySpec);
				return;
			}

			Logger.Log("Hotkey registration failed: " + error);
			if (_hotkeyRetryCount < 15)
			{
				// During a restart the old helper can still hold the hotkey
				// for a second or two. Retry before giving up.
				_hotkeyRetryCount++;
				if (_hotkeyRetryTimer == null)
				{
					_hotkeyRetryTimer = new WinTimer();
					_hotkeyRetryTimer.Interval = 2000;
					_hotkeyRetryTimer.Tick += delegate
					{
						_hotkeyRetryTimer.Stop();
						if (!string.IsNullOrEmpty(_hotkeySpec))
						{
							RegisterHotkey(_hotkeySpec);
						}
					};
				}
				_hotkeyRetryTimer.Start();
			}
			else
			{
				ShowBalloon(L("全局热键不可用", "Global hotkey unavailable"),
					L("无法注册 ", "Could not register ") + _hotkeySpec + "：" + error, ToolTipIcon.Warning);
			}
		}

		private void OnPluginConnected()
		{
			_pluginConnected = true;
			_quitting = false;
			Logger.Log("Plugin connected.");
			SendToPlugin("READY");
			SendToPlugin("AUTOSTART_STATE " + (IsAutostartEnabled() ? "1" : "0"));
			UpdateTrayText();

			if (_options.AutoHide && !_autoHideDone)
			{
				_autoHideStarted = DateTime.UtcNow;
				_autoHideTimer.Start();
				Logger.Log("Auto-hide armed; waiting for main window handle.");
			}
		}

		private void OnPluginDisconnected()
		{
			if (!_pluginConnected)
			{
				return;
			}
			_pluginConnected = false;
			Logger.Log("Plugin disconnected.");
			UpdateTrayText();

			// Safety: if the window is currently hidden and the plugin goes away,
			// bring it back after a short grace period. A plugin reload reconnects
			// within a second or two and cancels this timer.
			if (!_quitting && !_parentExited && !_windows.AnyVisible())
			{
				WinTimer safety = new WinTimer();
				safety.Interval = 5000;
				safety.Tick += delegate
				{
					safety.Stop();
					safety.Dispose();
					if (!_pluginConnected && !_quitting && !_parentExited && !_windows.AnyVisible())
					{
						Logger.Log("Plugin did not reconnect; showing Zotero as a safety measure.");
						_windows.ShowAll();
						UpdateTrayText();
					}
				};
				safety.Start();
			}
		}

		private void AutoHideTick()
		{
			if (_autoHideDone || _parentExited || _exiting)
			{
				_autoHideTimer.Stop();
				return;
			}
			if (!_pluginConnected)
			{
				_autoHideTimer.Stop();
				Logger.Log("Auto-hide cancelled: plugin never connected.");
				return;
			}
			if (_windows.Count == 0 && (DateTime.UtcNow - _autoHideStarted).TotalSeconds > 1)
			{
				_windows.DiscoverFallback();
			}
			if (_windows.Count > 0 && _windows.AnyVisible())
			{
				_windows.HideAll();
				_autoHideDone = true;
				_autoHideTimer.Stop();
				Logger.Log("Auto-hide complete.");
				UpdateTrayText();
				return;
			}
			if ((DateTime.UtcNow - _autoHideStarted).TotalSeconds > 20)
			{
				_autoHideTimer.Stop();
				Logger.Log("Auto-hide timed out; leaving the window visible.");
			}
		}

		private void HandleIpcCommand(string line)
		{
			if (string.IsNullOrEmpty(line))
			{
				return;
			}
			string command = line;
			string argument = "";
			int space = line.IndexOf(' ');
			if (space > 0)
			{
				command = line.Substring(0, space);
				argument = line.Substring(space + 1);
			}
			command = command.ToUpperInvariant();

			switch (command)
			{
				case "PING":
					SendToPlugin("PONG");
					break;
				case "SHOW":
					_windows.ShowAll();
					UpdateTrayText();
					break;
				case "HIDE":
					if (_windows.Count == 0)
					{
						_windows.DiscoverFallback();
					}
					_windows.HideAll();
					UpdateTrayText();
					break;
				case "TOGGLE":
					ToggleWindows();
					break;
				case "WINDOW_ADD":
					_windows.AddHandle(argument);
					UpdateTrayText();
					break;
				case "WINDOW_REMOVE":
					_windows.RemoveHandle(argument);
					UpdateTrayText();
					break;
				case "WINDOW_CLEAR":
					_windows.Clear();
					break;
				case "SET_HOTKEY":
					RegisterHotkey(argument);
					break;
				case "SET_LANG":
					if (!string.IsNullOrEmpty(argument))
					{
						_options.Lang = argument;
						RebuildMenuText();
					}
					break;
				case "SET_TOOLTIP":
					_tooltipOverride = argument ?? "";
					UpdateTrayText();
					break;
				case "SET_MENU":
					ApplyMenuOptions(argument);
					break;
				case "SET_CLICK":
					if (!string.IsNullOrEmpty(argument))
					{
						_options.ClickMode = argument;
					}
					break;
				case "SET_AUTOSTART":
					SetAutostart(argument == "1");
					break;
				case "OPEN_LOGS":
					OpenFolder(Logger.Dir);
					break;
				case "OPEN_DATA":
					OpenFolder(_options.DataDir);
					break;
				case "RESTARTING":
					_restartRequested = true;
					_pendingAction = true;
					_pendingActionName = "RESTART";
					_pendingTimer.Start();
					UpdateMenu();
					break;
				case "QUITTING":
					_quitting = true;
					UpdateTrayText();
					break;
				case "QUIT_CANCELED":
					_quitting = false;
					_restartRequested = false;
					_pendingAction = false;
					_pendingActionName = "";
					_pendingTimer.Stop();
					UpdateMenu();
					ShowBalloon(L("操作已取消", "Action cancelled"),
						L("Zotero 取消退出，托盘保持运行。", "Zotero cancelled the quit; the tray helper is still running."),
						ToolTipIcon.Info);
					UpdateTrayText();
					break;
				case "SHUTDOWN_HELPER":
					Logger.Log("Plugin requested helper shutdown.");
					ExitApplication();
					break;
			}
		}

		private void RebuildMenuText()
		{
			_restartItem.Text = L("重启 Zotero", "Restart Zotero");
			_quitItem.Text = L("退出 Zotero", "Quit Zotero");
			_syncItem.Text = L("立即同步", "Sync Now");
			_lookupItem.Text = L("按标识符添加条目…", "Add Item by Identifier…");
			_prefsItem.Text = L("设置…", "Preferences…");
			_autostartItem.Text = L("开机自动启动 Zotero", "Start Zotero with Windows");
			_openDataItem.Text = L("打开数据文件夹", "Open Data Folder");
			_openLogItem.Text = L("打开日志文件夹", "Open Log Folder");
			_aboutItem.Text = L("关于", "About");
		}

		private void ApplyMenuOptions(string options)
		{
			// Format: sync=1,lookup=1,opendata=1,click=toggle
			foreach (string part in options.Split(','))
			{
				string[] pair = part.Split('=');
				if (pair.Length != 2)
				{
					continue;
				}
				string key = pair[0].Trim().ToLowerInvariant();
				string value = pair[1].Trim();
				if (key == "sync")
				{
					_options.ShowSync = value == "1";
				}
				else if (key == "lookup")
				{
					_options.ShowLookup = value == "1";
				}
				else if (key == "opendata")
				{
					_options.ShowOpenData = value == "1";
				}
				else if (key == "click")
				{
					_options.ClickMode = value;
				}
			}
		}

		private void RequestAction(string command)
		{
			if (_pendingAction)
			{
				return;
			}
			if (!_pluginConnected)
			{
				ShowBalloon(L("Zotero 未连接", "Zotero not connected"),
					L("插件尚未连接，无法执行该操作。", "The plugin is not connected yet."), ToolTipIcon.Warning);
				return;
			}
			_pendingAction = true;
			_pendingActionName = command;
			_pendingTimer.Start();
			SendToPlugin(command);
			UpdateMenu();
			ShowBalloon(
				command == "RESTART" ? L("正在重启 Zotero", "Restarting Zotero") : L("正在退出 Zotero", "Quitting Zotero"),
				L("请稍候，正在通知 Zotero 正常关闭。", "Waiting for Zotero to shut down gracefully."),
				ToolTipIcon.Info);
			Logger.Log("Requested action: " + command);
		}

		private void PendingActionTimedOut()
		{
			_pendingTimer.Stop();
			if (!_pendingAction)
			{
				return;
			}
			_pendingAction = false;
			Logger.Log("Pending action timed out: " + _pendingActionName);
			ShowBalloon(L("Zotero 未响应", "Zotero did not respond"),
				L("可以再试一次，或在 Zotero 中手动退出。", "Try again, or quit from within Zotero."),
				ToolTipIcon.Warning);
			UpdateMenu();
		}

		private void ToggleAutostart()
		{
			bool enabled = !IsAutostartEnabled();
			SetAutostart(enabled);
			SendToPlugin("AUTOSTART_CHANGED " + (enabled ? "1" : "0"));
			ShowBalloon(L("开机启动", "Start with Windows"),
				enabled ? L("已设置为开机自动启动 Zotero。", "Zotero will start with Windows.")
					: L("已取消开机自动启动。", "Zotero will no longer start with Windows."),
				ToolTipIcon.Info);
			UpdateMenu();
		}

		private static bool IsAutostartEnabled()
		{
			try
			{
				using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
					@"Software\Microsoft\Windows\CurrentVersion\Run", false))
				{
					return key != null && key.GetValue("Zotero") != null;
				}
			}
			catch
			{
				return false;
			}
		}

		private void SetAutostart(bool enabled)
		{
			try
			{
				using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
					@"Software\Microsoft\Windows\CurrentVersion\Run", true))
				{
					if (key == null)
					{
						return;
					}
					if (enabled)
					{
						if (string.IsNullOrEmpty(_options.ZoteroExe) || !File.Exists(_options.ZoteroExe))
						{
							ShowBalloon(L("找不到 Zotero", "Zotero not found"),
								L("无法确定 zotero.exe 的路径。", "Could not determine the zotero.exe path."),
								ToolTipIcon.Error);
							return;
						}
						key.SetValue("Zotero", "\"" + _options.ZoteroExe + "\"");
					}
					else
					{
						key.DeleteValue("Zotero", false);
					}
				}
				Logger.Log("Autostart set to " + enabled);
			}
			catch (Exception ex)
			{
				Logger.Log("Could not update autostart: " + ex.Message);
				ShowBalloon(L("设置失败", "Could not update"),
					L("写入开机启动项失败。", "Failed to write the startup entry."), ToolTipIcon.Error);
			}
		}

		private void OpenFolder(string path)
		{
			try
			{
				if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
				{
					ShowBalloon(L("文件夹不存在", "Folder not found"), path ?? "", ToolTipIcon.Warning);
					return;
				}
				Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"")
				{
					UseShellExecute = true
				});
			}
			catch (Exception ex)
			{
				Logger.Log("Could not open folder '" + path + "': " + ex.Message);
			}
		}

		private void ShowAbout()
		{
			string text = "Minimize Zotero To Tray " + _options.PluginVersion + Environment.NewLine
				+ "Tray helper " + Assembly.GetExecutingAssembly().GetName().Version + Environment.NewLine
				+ "Zotero PID: " + _options.ZoteroPid + Environment.NewLine
				+ "Helper PID: " + Process.GetCurrentProcess().Id + Environment.NewLine
				+ "Hotkey: " + (string.IsNullOrEmpty(_options.Hotkey) ? "-" : _options.Hotkey) + Environment.NewLine
				+ "Log: " + Logger.Dir;
			MessageBox.Show(text, "Minimize Zotero To Tray", MessageBoxButtons.OK, MessageBoxIcon.Information);
		}

		private void ShowBalloon(string title, string text, ToolTipIcon icon)
		{
			try
			{
				if (_tray != null && _tray.Visible)
				{
					_tray.ShowBalloonTip(3500, title, text, icon);
				}
			}
			catch
			{
			}
		}

		private void SendToPlugin(string line)
		{
			if (_ipc == null)
			{
				return;
			}
			_ipc.Send(line);
		}

		public void Post(Action action)
		{
			lock (_uiQueueLock)
			{
				_uiQueue.Enqueue(action);
			}
		}

		private void DrainUiQueue()
		{
			while (true)
			{
				Action action = null;
				lock (_uiQueueLock)
				{
					if (_uiQueue.Count > 0)
					{
						action = _uiQueue.Dequeue();
					}
				}
				if (action == null)
				{
					break;
				}
				try
				{
					action();
				}
				catch (Exception ex)
				{
					Logger.Log("UI action failed: " + ex);
				}
			}
		}

		private void WatchParentProcess()
		{
			try
			{
				Process parent = Process.GetProcessById(_options.ZoteroPid);
				parent.WaitForExit();
			}
			catch
			{
			}
			_parentExited = true;
			Post(OnParentExited);
		}

		private void OnParentExited()
		{
			Logger.Log("Zotero process exited.");
			if (_restartRequested || (_pendingAction && _pendingActionName == "RESTART"))
			{
				// The hotkey window belongs to this UI thread. Release the
				// combination here, before the new instance starts its helper.
				try
				{
					_hotkeyWindow.Unregister();
					Logger.Log("Released global hotkey for restart.");
				}
				catch
				{
				}
				Thread restart = new Thread(RestartZotero);
				restart.IsBackground = true;
				restart.Name = "Zotero restart";
				restart.Start();
				return;
			}
			ExitApplication();
		}

		private void RestartZotero()
		{
			// The plugin performs a normal quit and leaves the relaunch to us,
			// because Zotero's eRestart drops command-line arguments such as
			// -profile and -datadir. Reuse the exact command line we captured
			// when this helper started.
			Logger.Log("Relaunching Zotero with its original command line.");
			Thread.Sleep(1000);
			WaitForProfileUnlock();
			Thread.Sleep(1500);
			bool started = false;
			int newPid = 0;
			DateTime launchTime = DateTime.UtcNow;
			try
			{
				ProcessStartInfo psi = BuildZoteroStartInfo();
				Logger.Log("Starting: " + psi.FileName + " " + psi.Arguments);
				Process startedProcess = Process.Start(psi);
				if (startedProcess != null)
				{
					newPid = startedProcess.Id;
				}
				Logger.Log("Started Zotero PID " + newPid);
				started = true;
			}
			catch (Exception ex)
			{
				Logger.Log("Restart launch failed: " + ex.Message);
			}
			if (!started && !string.IsNullOrEmpty(_options.ZoteroExe) && File.Exists(_options.ZoteroExe))
			{
				try
				{
					Logger.Log("Falling back to bare zotero.exe.");
					Process.Start(new ProcessStartInfo(_options.ZoteroExe) { UseShellExecute = true });
					started = true;
				}
				catch (Exception ex)
				{
					Logger.Log("Bare restart failed: " + ex.Message);
				}
			}
			if (started)
			{
				Post(delegate
				{
					_tooltipOverride = L("Zotero — 正在重启…", "Zotero — restarting…");
					UpdateTrayText();
				});
				// Keep the old tray icon alive until the new Zotero instance
				// has started its own helper. This avoids a period with no
				// tray icon during which a close would quit Zotero outright.
				WaitForNewHelper(launchTime, _options.ZoteroPid, 20000);
			}
			Thread.Sleep(500);
			AppendRestartResult(started);
			Post(ExitApplication);
		}

		private void WaitForProfileUnlock()
		{
			if (string.IsNullOrEmpty(_options.ProfileDir))
			{
				return;
			}
			string lockFile = Path.Combine(_options.ProfileDir, "parent.lock");
			for (int i = 0; i < 40; i++)
			{
				if (!File.Exists(lockFile))
				{
					return;
				}
				try
				{
					using (FileStream stream = new FileStream(lockFile, FileMode.Open,
						FileAccess.ReadWrite, FileShare.None))
					{
						Logger.Log("Profile lock is free.");
						return;
					}
				}
				catch (IOException)
				{
					Thread.Sleep(250);
				}
				catch (UnauthorizedAccessException)
				{
					Thread.Sleep(250);
				}
			}
			Logger.Log("Profile lock still held after 10s; starting Zotero anyway.");
		}

		private void WaitForNewHelper(DateTime launchTime, int oldZoteroPid, int timeoutMs)
		{
			// Process.Start() can return a short-lived launcher PID, so don't
			// rely on it. A fresh IPC file written after the launch means the
			// new instance's helper is up.
			DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
			while (DateTime.UtcNow < deadline)
			{
				try
				{
					foreach (string file in Directory.GetFiles(_options.IpcDir, "*.json"))
					{
						DateTime written = File.GetLastWriteTimeUtc(file);
						if (written < launchTime.AddSeconds(-1))
						{
							continue;
						}
						string text = File.ReadAllText(file);
						if (text.Contains("\"zoteroPid\":" + oldZoteroPid))
						{
							continue;
						}
						Logger.Log("New helper IPC file is up: " + file);
						return;
					}
				}
				catch (Exception ex)
				{
					Logger.Log("Could not check new helper IPC files: " + ex.Message);
				}
				Thread.Sleep(500);
			}
			Logger.Log("No new helper appeared within " + timeoutMs + "ms.");
		}

		private ProcessStartInfo BuildZoteroStartInfo()
		{
			string exe = _options.ZoteroExe;
			string arguments = "";
			string commandLine = _zoteroCommandLine;
			if (!string.IsNullOrEmpty(commandLine))
			{
				if (commandLine[0] == '"')
				{
					int end = commandLine.IndexOf('"', 1);
					if (end > 1)
					{
						exe = commandLine.Substring(1, end - 1);
						arguments = commandLine.Substring(end + 1).Trim();
					}
				}
				else
				{
					int space = commandLine.IndexOf(' ');
					if (space > 0)
					{
						exe = commandLine.Substring(0, space);
						arguments = commandLine.Substring(space + 1).Trim();
					}
					else
					{
						exe = commandLine.Trim();
					}
				}
			}
			if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
			{
				exe = _options.ZoteroExe;
			}
			ProcessStartInfo psi = new ProcessStartInfo(exe);
			psi.Arguments = arguments;
			psi.UseShellExecute = true;
			try
			{
				psi.WorkingDirectory = Path.GetDirectoryName(exe);
			}
			catch
			{
			}
			return psi;
		}

		private void AppendRestartResult(bool started)
		{
			try
			{
				File.AppendAllText(Path.Combine(Logger.Dir, "restart.log"),
					DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
					+ " started=" + started + " cmd=" + _zoteroCommandLine + Environment.NewLine,
					new UTF8Encoding(false));
			}
			catch
			{
			}
		}

		private static string GetZoteroCommandLine(int pid)
		{
			try
			{
				using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
					"SELECT CommandLine FROM Win32_Process WHERE ProcessId = " + pid))
				{
					foreach (ManagementObject item in searcher.Get())
					{
						object value = item["CommandLine"];
						if (value != null)
						{
							return value.ToString();
						}
					}
				}
			}
			catch (Exception ex)
			{
				Logger.Log("Could not read Zotero command line: " + ex.Message);
			}
			return "";
		}

		private void ExitApplication()
		{
			if (_exiting)
			{
				return;
			}
			_exiting = true;
			Logger.Log("Helper exiting.");
			try
			{
				_autoHideTimer.Stop();
				_pendingTimer.Stop();
				_selfTestTimer.Stop();
				_uiTimer.Stop();
				if (_hotkeyWindow != null)
				{
					_hotkeyWindow.Dispose();
				}
				if (_ipc != null)
				{
					_ipc.Stop();
				}
				if (_tray != null)
				{
					_tray.Visible = false;
					_tray.Dispose();
					_tray = null;
				}
			}
			catch (Exception ex)
			{
				Logger.Log("Error during exit: " + ex.Message);
			}
			try
			{
				_mutex.ReleaseMutex();
			}
			catch
			{
			}
			Application.Exit();
		}
	}

	internal sealed class WindowManager
	{
		private readonly int _pid;
		private readonly List<IntPtr> _handles = new List<IntPtr>();
		private readonly Dictionary<IntPtr, bool> _maximized = new Dictionary<IntPtr, bool>();
		private readonly object _sync = new object();

		public WindowManager(int pid)
		{
			_pid = pid;
		}

		public int Count
		{
			get
			{
				lock (_sync)
				{
					PruneInvalid();
					return _handles.Count;
				}
			}
		}

		public void AddHandle(string value)
		{
			long raw;
			if (!Int64.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw))
			{
				return;
			}
			IntPtr hwnd = new IntPtr(raw);
			if (!Util.IsValidHwnd(hwnd))
			{
				return;
			}
			lock (_sync)
			{
				if (!_handles.Contains(hwnd))
				{
					_handles.Add(hwnd);
					Logger.Log("Registered main window handle " + hwnd.ToString("X"));
				}
			}
		}

		public void RemoveHandle(string value)
		{
			long raw;
			if (!Int64.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw))
			{
				return;
			}
			IntPtr hwnd = new IntPtr(raw);
			lock (_sync)
			{
				_handles.Remove(hwnd);
				_maximized.Remove(hwnd);
			}
		}

		public void Clear()
		{
			lock (_sync)
			{
				_handles.Clear();
				_maximized.Clear();
			}
		}

		private void PruneInvalid()
		{
			for (int i = _handles.Count - 1; i >= 0; i--)
			{
				if (!Util.IsValidHwnd(_handles[i]))
				{
					_maximized.Remove(_handles[i]);
					_handles.RemoveAt(i);
				}
			}
		}

		public bool AnyVisible()
		{
			lock (_sync)
			{
				PruneInvalid();
				foreach (IntPtr hwnd in _handles)
				{
					if (NativeMethods.IsWindowVisible(hwnd))
					{
						return true;
					}
				}
				return false;
			}
		}

		public bool IsForeground()
		{
			IntPtr foreground = NativeMethods.GetForegroundWindow();
			lock (_sync)
			{
				PruneInvalid();
				foreach (IntPtr hwnd in _handles)
				{
					if (hwnd == foreground && NativeMethods.IsWindowVisible(hwnd))
					{
						return true;
					}
				}
			}
			return false;
		}

		public void HideAll()
		{
			lock (_sync)
			{
				PruneInvalid();
				foreach (IntPtr hwnd in _handles)
				{
					if (!NativeMethods.IsWindowVisible(hwnd))
					{
						continue;
					}
					_maximized[hwnd] = NativeMethods.IsZoomed(hwnd);
					NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
					Logger.Log("Hid window " + hwnd.ToString("X") + " (maximized=" + _maximized[hwnd] + ")");
				}
			}
		}

		public void ShowAll()
		{
			IntPtr target = IntPtr.Zero;
			lock (_sync)
			{
				PruneInvalid();
				foreach (IntPtr hwnd in _handles)
				{
					bool maximized;
					_maximized.TryGetValue(hwnd, out maximized);
					int command;
					if (NativeMethods.IsIconic(hwnd))
					{
						command = NativeMethods.SW_RESTORE;
					}
					else if (maximized)
					{
						command = NativeMethods.SW_MAXIMIZE;
					}
					else
					{
						command = NativeMethods.SW_RESTORE;
					}
					NativeMethods.ShowWindow(hwnd, command);
					target = hwnd;
					Logger.Log("Showed window " + hwnd.ToString("X") + " (state=" + command + ")");
				}
			}
			if (target != IntPtr.Zero)
			{
				BringToFront(target);
			}
		}

		public void Toggle(string clickMode)
		{
			bool anyVisible = AnyVisible();
			if (!anyVisible)
			{
				ShowAll();
				return;
			}
			if (clickMode == "show")
			{
				BringToFront(FindBestWindow());
				return;
			}
			if (IsForeground())
			{
				HideAll();
			}
			else
			{
				BringToFront(FindBestWindow());
			}
		}

		private IntPtr FindBestWindow()
		{
			IntPtr foreground = NativeMethods.GetForegroundWindow();
			lock (_sync)
			{
				PruneInvalid();
				foreach (IntPtr hwnd in _handles)
				{
					if (hwnd == foreground && NativeMethods.IsWindowVisible(hwnd))
					{
						return hwnd;
					}
				}
				foreach (IntPtr hwnd in _handles)
				{
					if (NativeMethods.IsWindowVisible(hwnd))
					{
						return hwnd;
					}
				}
			}
			return IntPtr.Zero;
		}

		public void BringToFront(IntPtr hwnd)
		{
			if (hwnd == IntPtr.Zero || !Util.IsValidHwnd(hwnd))
			{
				return;
			}
			try
			{
				IntPtr foreground = NativeMethods.GetForegroundWindow();
				uint foregroundPid;
				uint foregroundThread = NativeMethods.GetWindowThreadProcessId(foreground, out foregroundPid);
				uint currentThread = NativeMethods.GetCurrentThreadId();
				bool attached = false;
				if (foregroundThread != 0 && foregroundThread != currentThread)
				{
					attached = NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);
				}
				NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
				NativeMethods.SetForegroundWindow(hwnd);
				if (attached)
				{
					NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
				}
				Logger.Log("Brought window " + hwnd.ToString("X") + " to front.");
			}
			catch (Exception ex)
			{
				Logger.Log("Could not bring window to front: " + ex.Message);
			}
		}

		public void DiscoverFallback()
		{
			List<IntPtr> found = new List<IntPtr>();
			NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
			{
				uint pid;
				NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
				if (pid != (uint)_pid)
				{
					return true;
				}
				if (!NativeMethods.IsWindowVisible(hwnd) && !NativeMethods.IsIconic(hwnd))
				{
					// Hidden windows can still be the main window, so don't reject
					// them solely for being hidden. Reject zero-size tool windows.
				}
				StringBuilder className = new StringBuilder(256);
				NativeMethods.GetClassName(hwnd, className, className.Capacity);
				if (className.ToString() != "MozillaWindowClass")
				{
					return true;
				}
				int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
				if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
				{
					return true;
				}
				string title = GetTitle(hwnd);
				if (string.IsNullOrEmpty(title))
				{
					return true;
				}
				string lower = title.ToLowerInvariant();
				if (lower.Contains("preferences") || lower.Contains("about") || lower.Contains("update")
					|| title.Contains("设置") || title.Contains("首选项") || title.Contains("关于")
					|| title.Contains("更新"))
				{
					return true;
				}
				found.Add(hwnd);
				return true;
			}, IntPtr.Zero);

			lock (_sync)
			{
				foreach (IntPtr hwnd in found)
				{
					if (!_handles.Contains(hwnd))
					{
						_handles.Add(hwnd);
						Logger.Log("Discovered Zotero window " + hwnd.ToString("X") + " (" + GetTitle(hwnd) + ")");
					}
				}
			}
		}

		private static string GetTitle(IntPtr hwnd)
		{
			int length = NativeMethods.GetWindowTextLength(hwnd);
			if (length <= 0)
			{
				return "";
			}
			StringBuilder sb = new StringBuilder(length + 1);
			NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
			return sb.ToString();
		}
	}

	internal sealed class IpcServer
	{
		private readonly Options _options;
		private readonly TrayContext _owner;
		private readonly string _token;
		private readonly object _clientLock = new object();
		private TcpListener _listener;
		private TcpClient _client;
		private StreamWriter _writer;
		private Thread _acceptThread;
		private volatile bool _running;

		public event Action PluginConnected;
		public event Action PluginDisconnected;
		public event Action<string> CommandReceived;

		public IpcServer(Options options, TrayContext owner)
		{
			_options = options;
			_owner = owner;
			_token = Util.RandomToken();
		}

		public int Port
		{
			get { return _listener == null ? 0 : ((IPEndPoint)_listener.LocalEndpoint).Port; }
		}

		public void Start()
		{
			try
			{
				Directory.CreateDirectory(_options.IpcDir);
				_listener = new TcpListener(IPAddress.Loopback, 0);
				_listener.Start(4);
				_running = true;
				WriteInfoFile();
				_acceptThread = new Thread(AcceptLoop);
				_acceptThread.IsBackground = true;
				_acceptThread.Name = "Zotero tray IPC accept";
				_acceptThread.Start();
				Logger.Log("IPC listening on 127.0.0.1:" + Port);
			}
			catch (Exception ex)
			{
				Logger.Log("Could not start IPC server: " + ex);
			}
		}

		private string InfoFile
		{
			get { return Path.Combine(_options.IpcDir, _options.ZoteroPid + ".json"); }
		}

		private void WriteInfoFile()
		{
			try
			{
				string json = "{"
					+ "\"port\":" + Port + ","
					+ "\"token\":\"" + _token + "\","
					+ "\"helperPid\":" + Process.GetCurrentProcess().Id + ","
					+ "\"zoteroPid\":" + _options.ZoteroPid + ","
					+ "\"version\":\"" + EscapeJson(Assembly.GetExecutingAssembly().GetName().Version.ToString()) + "\","
					+ "\"pluginVersion\":\"" + EscapeJson(_options.PluginVersion) + "\","
					+ "\"started\":" + DateTimeOffset.UtcNow.ToUnixTimeSeconds()
					+ "}";
				string temp = InfoFile + ".tmp";
				File.WriteAllText(temp, json, new UTF8Encoding(false));
				if (File.Exists(InfoFile))
				{
					File.Delete(InfoFile);
				}
				File.Move(temp, InfoFile);
				Logger.Log("Wrote IPC info file " + InfoFile);
			}
			catch (Exception ex)
			{
				Logger.Log("Could not write IPC info file: " + ex.Message);
			}
		}

		private static string EscapeJson(string value)
		{
			if (value == null)
			{
				return "";
			}
			return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
		}

		private void AcceptLoop()
		{
			while (_running)
			{
				TcpClient client;
				try
				{
					client = _listener.AcceptTcpClient();
				}
				catch
				{
					break;
				}
				ThreadPool.QueueUserWorkItem(delegate(object state) { HandleClient((TcpClient)state); }, client);
			}
		}

		private void HandleClient(TcpClient client)
		{
			string remote = "?";
			try
			{
				remote = client.Client.RemoteEndPoint.ToString();
				client.NoDelay = true;
				client.ReceiveTimeout = 15000;
				NetworkStream stream = client.GetStream();
				StreamReader reader = new StreamReader(stream, new UTF8Encoding(false), false, 4096, true);
				StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, true);
				writer.AutoFlush = true;

				string hello = reader.ReadLine();
				if (hello == null || !hello.StartsWith("HELLO ", StringComparison.Ordinal))
				{
					Logger.Log("Rejected IPC client " + remote + ": missing HELLO.");
					client.Close();
					return;
				}
				string[] parts = hello.Split(' ');
				if (parts.Length < 2 || parts[1] != _token)
				{
					Logger.Log("Rejected IPC client " + remote + ": bad token.");
					client.Close();
					return;
				}

				// The plugin keeps this connection open and has no heartbeat.
				// After the handshake, wait indefinitely for commands.
				client.ReceiveTimeout = 0;

				lock (_clientLock)
				{
					CloseClientLocked();
					_client = client;
					_writer = writer;
				}
				Logger.Log("Accepted plugin connection from " + remote + ".");
				if (PluginConnected != null)
				{
					PluginConnected();
				}

				while (_running)
				{
					string line = reader.ReadLine();
					if (line == null)
					{
						break;
					}
					line = line.Trim();
					if (line.Length == 0)
					{
						continue;
					}
					if (CommandReceived != null)
					{
						CommandReceived(line);
					}
				}
			}
			catch (Exception ex)
			{
				Logger.Log("IPC client error (" + remote + "): " + ex.Message);
			}
			finally
			{
				bool wasCurrent = false;
				lock (_clientLock)
				{
					if (_client == client)
					{
						CloseClientLocked();
						wasCurrent = true;
					}
				}
				try
				{
					client.Close();
				}
				catch
				{
				}
				if (wasCurrent)
				{
					Logger.Log("Plugin connection closed.");
					if (PluginDisconnected != null)
					{
						PluginDisconnected();
					}
				}
			}
		}

		public bool Send(string line)
		{
			lock (_clientLock)
			{
				if (_writer == null)
				{
					return false;
				}
				try
				{
					_writer.WriteLine(line);
					_writer.Flush();
					return true;
				}
				catch (Exception ex)
				{
					Logger.Log("IPC send failed: " + ex.Message);
					return false;
				}
			}
		}

		public void Stop()
		{
			_running = false;
			try
			{
				if (_listener != null)
				{
					_listener.Stop();
				}
			}
			catch
			{
			}
			lock (_clientLock)
			{
				CloseClientLocked();
			}
			try
			{
				if (File.Exists(InfoFile))
				{
					string contents = File.ReadAllText(InfoFile);
					if (contents.Contains("\"helperPid\":" + Process.GetCurrentProcess().Id))
					{
						File.Delete(InfoFile);
					}
				}
			}
			catch
			{
			}
		}

		private void CloseClientLocked()
		{
			try
			{
				if (_writer != null)
				{
					_writer.Flush();
					_writer.Dispose();
				}
			}
			catch
			{
			}
			_writer = null;
			try
			{
				if (_client != null)
				{
					_client.Close();
				}
			}
			catch
			{
			}
			_client = null;
		}
	}

	internal sealed class HotkeyWindow : NativeWindow, IDisposable
	{
		private const int WmHotkey = 0x0312;
		private const int HotkeyId = 0x5A54;
		private bool _registered;

		public event Action HotkeyPressed;

		public HotkeyWindow()
		{
			CreateParams cp = new CreateParams();
			cp.Parent = new IntPtr(-3); // HWND_MESSAGE
			CreateHandle(cp);
		}

		public bool Register(string spec, out string error)
		{
			error = "";
			Unregister();
			uint modifiers;
			uint virtualKey;
			if (!TryParse(spec, out modifiers, out virtualKey, out error))
			{
				return false;
			}
			if (!NativeMethods.RegisterHotKey(Handle, HotkeyId, modifiers | NativeMethods.MOD_NOREPEAT, virtualKey))
			{
				error = "the combination is already used by another application";
				return false;
			}
			_registered = true;
			return true;
		}

		public void Unregister()
		{
			if (_registered)
			{
				try
				{
					NativeMethods.UnregisterHotKey(Handle, HotkeyId);
				}
				catch
				{
				}
				_registered = false;
			}
		}

		protected override void WndProc(ref Message m)
		{
			if (m.Msg == WmHotkey && m.WParam.ToInt32() == HotkeyId)
			{
				if (HotkeyPressed != null)
				{
					HotkeyPressed();
				}
				return;
			}
			base.WndProc(ref m);
		}

		public void Dispose()
		{
			Unregister();
			if (Handle != IntPtr.Zero)
			{
				DestroyHandle();
			}
		}

		private static bool TryParse(string spec, out uint modifiers, out uint virtualKey, out string error)
		{
			modifiers = 0;
			virtualKey = 0;
			error = "";
			if (string.IsNullOrWhiteSpace(spec))
			{
				error = "empty hotkey";
				return false;
			}
			string[] parts = spec.Split('+');
			if (parts.Length == 0)
			{
				error = "invalid hotkey";
				return false;
			}
			for (int i = 0; i < parts.Length - 1; i++)
			{
				string mod = parts[i].Trim().ToLowerInvariant();
				if (mod == "ctrl" || mod == "control")
				{
					modifiers |= NativeMethods.MOD_CONTROL;
				}
				else if (mod == "alt")
				{
					modifiers |= NativeMethods.MOD_ALT;
				}
				else if (mod == "shift")
				{
					modifiers |= NativeMethods.MOD_SHIFT;
				}
				else if (mod == "win" || mod == "windows" || mod == "meta")
				{
					modifiers |= NativeMethods.MOD_WIN;
				}
				else
				{
					error = "unknown modifier '" + parts[i] + "'";
					return false;
				}
			}
			string key = parts[parts.Length - 1].Trim();
			if (key.Length == 0)
			{
				error = "missing key";
				return false;
			}
			if (key.Length == 1)
			{
				char c = char.ToUpperInvariant(key[0]);
				if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
				{
					virtualKey = c;
					return true;
				}
				if (c == ' ')
				{
					virtualKey = 0x20;
					return true;
				}
			}
			string normalized = key.ToLowerInvariant();
			if (normalized.StartsWith("f", StringComparison.Ordinal))
			{
				int number;
				if (Int32.TryParse(normalized.Substring(1), out number) && number >= 1 && number <= 24)
				{
					virtualKey = (uint)(0x70 + number - 1);
					return true;
				}
			}
			switch (normalized)
			{
				case "space": virtualKey = 0x20; return true;
				case "tab": virtualKey = 0x09; return true;
				case "enter":
				case "return": virtualKey = 0x0D; return true;
				case "esc":
				case "escape": virtualKey = 0x1B; return true;
				case "backspace": virtualKey = 0x08; return true;
				case "delete":
				case "del": virtualKey = 0x2E; return true;
				case "insert":
				case "ins": virtualKey = 0x2D; return true;
				case "home": virtualKey = 0x24; return true;
				case "end": virtualKey = 0x23; return true;
				case "pageup":
				case "pgup": virtualKey = 0x21; return true;
				case "pagedown":
				case "pgdn": virtualKey = 0x22; return true;
				case "up": virtualKey = 0x26; return true;
				case "down": virtualKey = 0x28; return true;
				case "left": virtualKey = 0x25; return true;
				case "right": virtualKey = 0x27; return true;
				case "pause": virtualKey = 0x13; return true;
				case "printscreen": virtualKey = 0x2C; return true;
				case "scrolllock": virtualKey = 0x91; return true;
				case "numlock": virtualKey = 0x90; return true;
				case "capslock": virtualKey = 0x14; return true;
			}
			error = "unknown key '" + key + "'";
			return false;
		}
	}

	internal static class NativeMethods
	{
		public const int SW_HIDE = 0;
		public const int SW_RESTORE = 9;
		public const int SW_MAXIMIZE = 3;
		public const int SW_MINIMIZE = 6;
		public const int GWL_EXSTYLE = -20;
		public const int WS_EX_TOOLWINDOW = 0x00000080;
		public const uint MOD_ALT = 0x0001;
		public const uint MOD_CONTROL = 0x0002;
		public const uint MOD_SHIFT = 0x0004;
		public const uint MOD_WIN = 0x0008;
		public const uint MOD_NOREPEAT = 0x4000;

		public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

		[DllImport("user32.dll")]
		public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

		[DllImport("user32.dll")]
		public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

		[DllImport("user32.dll")]
		public static extern bool IsWindow(IntPtr hWnd);

		[DllImport("user32.dll")]
		public static extern bool IsWindowVisible(IntPtr hWnd);

		[DllImport("user32.dll")]
		public static extern bool IsIconic(IntPtr hWnd);

		[DllImport("user32.dll")]
		public static extern bool IsZoomed(IntPtr hWnd);

		[DllImport("user32.dll")]
		public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

		[DllImport("user32.dll")]
		public static extern bool SetForegroundWindow(IntPtr hWnd);

		[DllImport("user32.dll")]
		public static extern IntPtr GetForegroundWindow();

		[DllImport("user32.dll")]
		public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

		[DllImport("kernel32.dll")]
		public static extern uint GetCurrentThreadId();

		[DllImport("user32.dll")]
		public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

		[DllImport("user32.dll")]
		public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

		[DllImport("user32.dll")]
		public static extern int GetWindowTextLength(IntPtr hWnd);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

		[DllImport("user32.dll")]
		public static extern int GetWindowLong(IntPtr hWnd, int nIndex);
	}
}
