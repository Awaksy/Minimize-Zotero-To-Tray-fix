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
using System.Runtime.CompilerServices;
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
[assembly: AssemblyVersion("2.0.2.0")]
[assembly: AssemblyFileVersion("2.0.2.0")]

namespace ZoteroTray
{
	internal static class Program
	{
		[STAThread]
		private static void Main(string[] args)
		{
			EnableDpiAwareness();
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
			Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
			Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
			{
				Logger.Log("UI thread exception: " + e.Exception);
			};

			bool createdNew;
			Mutex mutex = new Mutex(true, @"Local\ZoteroTrayHelper_" + options.ZoteroPid, out createdNew);
			if (!createdNew)
			{
				if (!WaitForReplacedHelper(mutex, options.ReplacePid))
				{
					Logger.Log("A helper for this Zotero process is already running; exiting.");
					try { mutex.Close(); } catch {}
					return;
				}
			}
			else if (options.ReplacePid > 0)
			{
				CleanupStaleHelper(options.ReplacePid);
			}

			try
			{
				try
				{
					using (TrayContext context = new TrayContext(options))
					{
						Application.Run(context);
					}
				}
				finally
				{
					mutex.ReleaseMutex();
					mutex.Close();
				}
			}
			catch (Exception ex)
			{
				Logger.Log("Fatal error: " + ex);
				MessageBox.Show("Zotero Tray Helper failed to start:\n\n" + ex.Message,
					"Zotero Tray Helper", MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
		}

		private static void EnableDpiAwareness()
		{
			try
			{
				if (NativeMethods.SetProcessDpiAwarenessContext(new IntPtr(-4)))
				{
					return;
				}
			}
			catch (EntryPointNotFoundException) {}
			NativeMethods.SetProcessDPIAware();
		}

		private static bool WaitForReplacedHelper(Mutex mutex, int replacePid)
		{
			if (replacePid <= 0 || replacePid == Process.GetCurrentProcess().Id)
			{
				return false;
			}
			try
			{
				if (mutex.WaitOne(1200))
				{
					return true;
				}
			}
			catch (AbandonedMutexException)
			{
				return true;
			}
			catch
			{
			}
			CleanupStaleHelper(replacePid);
			try
			{
				return mutex.WaitOne(1500);
			}
			catch (AbandonedMutexException)
			{
				return true;
			}
			catch
			{
				return false;
			}
		}

		private static void CleanupStaleHelper(int replacePid)
		{
			if (replacePid <= 0 || replacePid == Process.GetCurrentProcess().Id)
			{
				return;
			}
			try
			{
				Process proc = Process.GetProcessById(replacePid);
				if (proc.HasExited)
				{
					return;
				}
				if (!proc.ProcessName.StartsWith("ZoteroTrayHelper", StringComparison.OrdinalIgnoreCase))
				{
					Logger.Log("Refusing to terminate non-helper PID " + replacePid + " (" + proc.ProcessName + ")");
					return;
				}
				if (!proc.WaitForExit(1000))
				{
					proc.Kill();
					proc.WaitForExit(1500);
					Logger.Log("Removed stale helper PID " + replacePid);
				}
			}
			catch (Exception ex)
			{
				Logger.Log("Could not clean up stale helper PID " + replacePid + ": " + ex.Message);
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
		public int ReplacePid;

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
					case "replace-pid":
						Int32.TryParse(value, out o.ReplacePid);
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
					using (Process process = Process.GetProcessById(o.ZoteroPid))
					{
						o.ZoteroExe = process.MainModule.FileName;
					}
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
		private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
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

		public static void PruneOldLogs()
		{
			try
			{
				FileInfo[] logs = new DirectoryInfo(Dir).GetFiles("helper-*.log");
				Array.Sort(logs, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
				for (int i = 10; i < logs.Length; i++)
				{
					try
					{
						logs[i].Delete();
						File.Delete(logs[i].FullName + ".1");
					}
					catch (IOException) {}
					catch (UnauthorizedAccessException) {}
				}
			}
			catch (Exception ex)
			{
				Log("Could not prune logs: " + ex.Message);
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
						Utf8);
				}
				catch
				{
				}
			}
		}
	}

	internal sealed class TrayContext : ApplicationContext
	{
		private const string AutostartFlag = "-zotero-tray-autostart";

		private readonly Options _options;
		private readonly bool _launchedFromAutostart;
		private readonly WindowManager _windows;
		private readonly IpcServer _ipc;
		private readonly HotkeyWindow _hotkeyWindow;
		private readonly Queue<Action> _uiQueue = new Queue<Action>();
		private readonly object _uiQueueLock = new object();
		private int _drainPosted;
		private readonly WinTimer _autoHideTimer;
		private readonly WinTimer _pendingTimer;
		private readonly WinTimer _selfTestTimer;

		private NotifyIcon _tray;
		private Icon _trayIcon;
		private ContextMenuStrip _menu;
		private Font _menuFont;
		private Form _aboutForm;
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
		private bool _autoHidePreference;
		private bool _autoHideDone;
		private DateTime _autoHideStarted;
		private bool _pendingAction;
		private string _pendingActionName = "";
		private bool _restartRequested;
		private readonly string _zoteroCommandLine;
		private WinTimer _hotkeyRetryTimer;
		private WinTimer _disconnectSafetyTimer;
		private int _hotkeyRetryCount;
		private string _hotkeySpec = "";
		private string _lastHotkeyError = "";
		private bool _parentExited;
		private bool _exiting;
		private bool _quitting;
		private string _tooltipOverride = "";
		private DateTime _lastClickUtc = DateTime.MinValue;
		private IntPtr _fgHook = IntPtr.Zero;
		private NativeMethods.WinEventDelegate _fgHookProc;
		private IntPtr _lastNonTrayForeground = IntPtr.Zero;
		private readonly uint _selfPid = (uint)Process.GetCurrentProcess().Id;

		public TrayContext(Options options)
		{
			_options = options;
			_autoHidePreference = options.AutoHide;
			_windows = new WindowManager(options.ZoteroPid);
			_hotkeyWindow = new HotkeyWindow();
			_hotkeyWindow.DrainRequested += DrainUiQueue;
			_hotkeyWindow.HotkeyPressed += delegate { Post(delegate { ToggleWindows("toggle"); }); };
			_ipc = new IpcServer(options);

			CaptureForegroundIfApp(NativeMethods.GetForegroundWindow());
			_fgHookProc = new NativeMethods.WinEventDelegate(OnForegroundWinEvent);
			try
			{
				_fgHook = NativeMethods.SetWinEventHook(
					NativeMethods.EVENT_SYSTEM_FOREGROUND,
					NativeMethods.EVENT_SYSTEM_FOREGROUND,
					IntPtr.Zero,
					_fgHookProc,
					0,
					0,
					NativeMethods.WINEVENT_OUTOFCONTEXT);
			}
			catch (Exception ex)
			{
				Logger.Log("Could not install foreground hook: " + ex.Message);
			}

			_autoHideTimer = new WinTimer();
			_autoHideTimer.Interval = 50;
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

			_ipc.PluginConnected += delegate { Post(OnPluginConnected); };
			_ipc.PluginDisconnected += delegate { Post(OnPluginDisconnected); };
			_ipc.CommandReceived += delegate(string line) { Post(delegate { HandleIpcCommand(line); }); };
			_zoteroCommandLine = GetZoteroCommandLine(options.ZoteroPid);
			_launchedFromAutostart = HasAutostartFlag(_zoteroCommandLine);
			Logger.Log("Zotero command line: " + (string.IsNullOrEmpty(_zoteroCommandLine) ? "(unavailable)" : _zoteroCommandLine));
			_ipc.Start();

			try
			{
				CreateTray();
				RegisterHotkey(options.Hotkey, true, false);

				Thread watcher = new Thread(WatchParentProcess);
				watcher.IsBackground = true;
				watcher.Name = "Zotero parent watcher";
				watcher.Start();
			}
			catch
			{
				DisposeResources();
				throw;
			}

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
			_menu.Font = _menuFont = CreateUiFont();
			_menu.Opening += delegate
			{
				ApplyMenuTheme();
				UpdateMenu();
			};

			_showHideItem = new ToolStripMenuItem();
			_showHideItem.Click += delegate { HideOrShowWindows(); };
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
			_prefsItem.Click += delegate
			{
				NativeMethods.AllowSetForegroundWindow((uint)_options.ZoteroPid);
				SendToPlugin("OPEN_PREFS");
			};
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
			foreach (ToolStripItem item in _menu.Items)
			{
				if (item is ToolStripMenuItem)
				{
					item.Padding = new Padding(6, 3, 12, 3);
				}
			}
			ApplyMenuTheme();

			_tray = new NotifyIcon();
			_tray.Icon = _trayIcon = LoadTrayIcon();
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
				ToggleWindows(_options.ClickMode);
			};

			UpdateTrayText();
		}

		private Font CreateUiFont()
		{
			return new Font(L("Microsoft YaHei UI", "Segoe UI"), 9f);
		}

		private void ApplyMenuTheme()
		{
			if (SystemInformation.HighContrast)
			{
				_menu.RenderMode = ToolStripRenderMode.System;
				_menu.ForeColor = SystemColors.MenuText;
				return;
			}
			bool dark = _options.SelfTestSeconds <= 0 && TrayColors.IsDark(true);
			TrayMenuRenderer renderer = _menu.Renderer as TrayMenuRenderer;
			if (renderer == null || renderer.Colors.Dark != dark)
			{
				TrayColors colors = new TrayColors(dark);
				_menu.Renderer = new TrayMenuRenderer(colors);
				_menu.ForeColor = colors.Text;
			}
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
			return (Icon)SystemIcons.Application.Clone();
		}

		private void UpdateMenu()
		{
			_windows.DiscoverFallback();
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

		private void OnForegroundWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
		{
			CaptureForegroundIfApp(hwnd);
		}

		private void CaptureForegroundIfApp(IntPtr hwnd)
		{
			if (hwnd == IntPtr.Zero || !Util.IsValidHwnd(hwnd))
			{
				return;
			}
			if (WindowManager.IsTrayOrShellWindow(hwnd, _selfPid))
			{
				return;
			}
			_lastNonTrayForeground = hwnd;
			_windows.RememberForeground(hwnd);
		}

		private void HideOrShowWindows()
		{
			_windows.DiscoverFallback();
			if (_windows.Count == 0)
			{
				Logger.Log("Show/hide menu item clicked but no Zotero main window is known yet.");
				UpdateTrayText();
				return;
			}
			if (_windows.AnyVisible())
			{
				_windows.HideAll();
			}
			else
			{
				_windows.ShowAll();
				CaptureForegroundIfApp(NativeMethods.GetForegroundWindow());
			}
			UpdateTrayText();
		}

		private void ToggleWindows(string clickMode)
		{
			_windows.DiscoverFallback();
			if (_windows.Count == 0)
			{
				Logger.Log("Toggle requested but no Zotero main window is known yet.");
				UpdateTrayText();
				return;
			}
			CaptureForegroundIfApp(NativeMethods.GetForegroundWindow());
			_windows.Toggle(clickMode, _lastNonTrayForeground, _selfPid);
			UpdateTrayText();
		}

		private void RegisterHotkey(string spec, bool allowRetry, bool notifyUi)
		{
			string nextSpec = spec ?? "";
			if (_hotkeyRetryTimer != null)
			{
				_hotkeyRetryTimer.Stop();
			}
			if (string.IsNullOrWhiteSpace(nextSpec))
			{
				_hotkeySpec = "";
				_hotkeyWindow.Unregister();
				_hotkeyRetryCount = 0;
				_lastHotkeyError = "";
				_options.Hotkey = "";
				Logger.Log("No global hotkey configured.");
				if (notifyUi)
				{
					SendToPlugin("HOTKEY_RESULT OK ");
				}
				return;
			}

			string error;
			if (_hotkeyWindow.Register(nextSpec, out error))
			{
				_hotkeySpec = nextSpec;
				_hotkeyRetryCount = 0;
				_lastHotkeyError = "";
				_options.Hotkey = nextSpec;
				Logger.Log("Registered global hotkey: " + nextSpec);
				if (notifyUi)
				{
					SendToPlugin("HOTKEY_RESULT OK " + nextSpec);
				}
				return;
			}

			Logger.Log("Hotkey registration failed: " + error);
			if (allowRetry && _hotkeyRetryCount < 15)
			{
				_hotkeySpec = nextSpec;
				_lastHotkeyError = error;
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
							RegisterHotkey(_hotkeySpec, true, true);
						}
					};
				}
				_hotkeyRetryTimer.Start();
			}
			else
			{
				if (!_hotkeyWindow.IsRegistered)
				{
					_hotkeySpec = allowRetry ? nextSpec : "";
					if (!allowRetry)
					{
						_options.Hotkey = "";
					}
					_lastHotkeyError = error;
				}
				if (notifyUi)
				{
					SendToPlugin("HOTKEY_RESULT ERR " + error);
				}
				if (allowRetry)
				{
					ShowBalloon(L("全局热键不可用", "Global hotkey unavailable"),
						L("无法注册 ", "Could not register ") + nextSpec + "：" + error, ToolTipIcon.Warning);
				}
			}
		}

		private void OnPluginConnected()
		{
			StopDisconnectSafetyTimer();
			_pluginConnected = true;
			_quitting = false;
			Logger.Log("Plugin connected.");
			_windows.DiscoverFallback();
			bool autostartEnabled = IsAutostartEnabled();
			if (autostartEnabled && _options.SelfTestSeconds <= 0)
			{
				EnsureAutostartEntryFlag();
			}
			SendToPlugin("READY");
			SendToPlugin("AUTOSTART_STATE " + (autostartEnabled ? "1" : "0"));
			if (_hotkeyWindow.IsRegistered)
			{
				SendToPlugin("HOTKEY_RESULT OK " + _hotkeySpec);
			}
			else if (!string.IsNullOrEmpty(_lastHotkeyError) && (_hotkeyRetryTimer == null || !_hotkeyRetryTimer.Enabled))
			{
				SendToPlugin("HOTKEY_RESULT ERR " + _lastHotkeyError);
			}
			UpdateTrayText();

			if (_options.AutoHide && _launchedFromAutostart && !_autoHideDone)
			{
				_autoHideStarted = DateTime.UtcNow;
				_autoHideTimer.Start();
				Logger.Log("Auto-hide armed for Windows autostart; waiting for main window handle.");
				AutoHideTick(false);
			}
			else if (_options.AutoHide && !_launchedFromAutostart)
			{
				Logger.Log("Auto-hide skipped: Zotero was launched manually (no Windows autostart marker).");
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
				_disconnectSafetyTimer = new WinTimer();
				_disconnectSafetyTimer.Interval = 5000;
				_disconnectSafetyTimer.Tick += delegate
				{
					StopDisconnectSafetyTimer();
					if (!_pluginConnected && !_quitting && !_parentExited && !_windows.AnyVisible())
					{
						Logger.Log("Plugin did not reconnect; showing Zotero as a safety measure.");
						_windows.ShowAll();
						UpdateTrayText();
					}
				};
				_disconnectSafetyTimer.Start();
			}
		}

		private void StopDisconnectSafetyTimer()
		{
			if (_disconnectSafetyTimer != null)
			{
				_disconnectSafetyTimer.Stop();
				_disconnectSafetyTimer.Dispose();
				_disconnectSafetyTimer = null;
			}
		}

		private void AutoHideTick(bool discoverIfMissing = true)
		{
			if (_autoHideDone || _quitting || _parentExited || _exiting)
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
			if (discoverIfMissing && _windows.Count == 0)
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
					_windows.DiscoverFallback();
					_windows.ShowAll();
					UpdateTrayText();
					SendToPlugin("WINDOW_SHOWN");
					break;
				case "SHOW_WINDOW":
					_windows.ShowPreferences(argument);
					break;
				case "HIDE":
					_windows.DiscoverFallback();
					_windows.HideAll();
					UpdateTrayText();
					break;
				case "TOGGLE":
					ToggleWindows("toggle");
					break;
				case "DISCOVER":
					_windows.DiscoverFallback();
					if (_autoHideTimer.Enabled)
					{
						AutoHideTick(false);
					}
					UpdateTrayText();
					break;
				case "WINDOW_ADD":
					_windows.AddHandle(argument);
					if (_autoHideTimer.Enabled)
					{
						AutoHideTick();
					}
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
					if (string.Equals(argument ?? "", _hotkeySpec ?? "", StringComparison.OrdinalIgnoreCase))
					{
						if (_hotkeyWindow.IsRegistered || string.IsNullOrWhiteSpace(_hotkeySpec))
						{
							SendToPlugin("HOTKEY_RESULT OK " + (_hotkeySpec ?? ""));
							break;
						}
						if (_hotkeyRetryTimer != null && _hotkeyRetryTimer.Enabled)
						{
							break;
						}
					}
					_hotkeyRetryCount = 0;
					RegisterHotkey(argument, false, true);
					break;
				case "SET_HOTKEY_NOW":
					_hotkeyRetryCount = 0;
					RegisterHotkey(argument, false, true);
					break;
				case "SET_LANG":
					if (!string.IsNullOrEmpty(argument) && argument != _options.Lang)
					{
						_options.Lang = argument;
						RebuildMenuText();
						UpdateTrayText();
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
					if (!SetAutostart(argument == "1"))
					{
						SendToPlugin("AUTOSTART_STATE " + (IsAutostartEnabled() ? "1" : "0"));
					}
					break;
				case "SET_AUTOHIDE":
					_autoHidePreference = argument == "1";
					break;
				case "SYNC_STARTED":
					ShowBalloon("Zotero", L("已开始同步 Zotero。", "Started syncing Zotero."), ToolTipIcon.Info);
					break;
				case "SYNC_FAILED":
					ShowBalloon("Zotero", L("同步失败，请查看 Zotero 日志。", "Sync failed. Check the Zotero log."), ToolTipIcon.Warning);
					break;
				case "OPEN_LOGS":
					OpenFolder(Logger.Dir);
					break;
				case "OPEN_DATA":
					OpenFolder(_options.DataDir);
					break;
				case "RESTARTING":
					_quitting = true;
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
			Font oldFont = _menuFont;
			_menu.Font = _menuFont = CreateUiFont();
			if (oldFont != null)
			{
				oldFont.Dispose();
			}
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
			if (command == "QUIT")
			{
				_restartRequested = false;
			}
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
			if (_pendingActionName == "RESTART")
			{
				_quitting = false;
			}
			_pendingActionName = "";
			_restartRequested = false;
			ShowBalloon(L("Zotero 未响应", "Zotero did not respond"),
				L("可以再试一次，或在 Zotero 中手动退出。", "Try again, or quit from within Zotero."),
				ToolTipIcon.Warning);
			UpdateMenu();
		}

		private void ToggleAutostart()
		{
			bool enabled = !IsAutostartEnabled();
			if (!SetAutostart(enabled))
			{
				SendToPlugin("AUTOSTART_CHANGED " + (IsAutostartEnabled() ? "1" : "0"));
				UpdateMenu();
				return;
			}
			SendToPlugin("AUTOSTART_CHANGED " + (enabled ? "1" : "0"));
			string message = enabled ? L("已设置为开机自动启动 Zotero。", "Zotero will start with Windows.")
				: L("已取消开机自动启动。", "Zotero will no longer start with Windows.");
			if (enabled && !_autoHidePreference)
			{
				message += L("如需静默启动，可在设置中开启“开机自动启动时隐藏到托盘”。",
					" For silent startup, enable ‘Hide to tray when started with Windows’ in Preferences.");
			}
			ShowBalloon(L("开机启动", "Start with Windows"), message, ToolTipIcon.Info);
			UpdateMenu();
		}

		private static bool IsAutostartEnabled()
		{
			try
			{
				using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
					@"Software\Microsoft\Windows\CurrentVersion\Run", false))
				{
					if (key == null || key.GetValue("Zotero") == null)
					{
						return false;
					}
				}
				using (RegistryKey approved = Registry.CurrentUser.OpenSubKey(
					@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", false))
				{
					if (approved != null)
					{
						byte[] state = approved.GetValue("Zotero") as byte[];
						if (state != null && state.Length > 0 && (state[0] & 1) == 1)
						{
							return false;
						}
					}
				}
				return true;
			}
			catch
			{
				return false;
			}
		}

		private static void EnsureAutostartEntryFlag()
		{
			const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
			try
			{
				using (RegistryKey key = Registry.CurrentUser.OpenSubKey(run, false))
				{
					string command = key == null ? null
						: key.GetValue("Zotero", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
					if (string.IsNullOrWhiteSpace(command) || HasAutostartFlag(command))
					{
						return;
					}
				}
				using (RegistryKey key = Registry.CurrentUser.OpenSubKey(run, true))
				{
					string command = key == null ? null
						: key.GetValue("Zotero", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
					if (string.IsNullOrWhiteSpace(command) || HasAutostartFlag(command))
					{
						return;
					}
					key.SetValue("Zotero", command + " " + AutostartFlag, key.GetValueKind("Zotero"));
					Logger.Log("Migrated Zotero autostart entry to include the Windows autostart marker.");
				}
			}
			catch (Exception ex)
			{
				Logger.Log("Could not migrate Zotero autostart entry: " + ex.Message);
			}
		}

		private bool SetAutostart(bool enabled)
		{
			try
			{
				using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
					@"Software\Microsoft\Windows\CurrentVersion\Run", true))
				{
					if (key == null)
					{
						ShowBalloon(L("设置失败", "Could not update"),
							L("无法打开开机启动注册表项。", "Could not open the startup registry key."), ToolTipIcon.Error);
						return false;
					}
					if (enabled)
					{
						string exe;
						string arguments;
						SplitCommandLine(_zoteroCommandLine, _options.ZoteroExe, out exe, out arguments);
						if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
						{
							ShowBalloon(L("找不到 Zotero", "Zotero not found"),
								L("无法确定 zotero.exe 的路径。", "Could not determine the zotero.exe path."),
								ToolTipIcon.Error);
							return false;
						}
						string command = "\"" + exe + "\" " + EnsureAutostartFlag(arguments);
						key.SetValue("Zotero", command);
						try
						{
							using (RegistryKey approved = Registry.CurrentUser.OpenSubKey(
								@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", true))
							{
								if (approved != null)
								{
									approved.DeleteValue("Zotero", false);
								}
							}
						}
						catch
						{
						}
						Logger.Log("Autostart enabled: " + command);
					}
					else
					{
						key.DeleteValue("Zotero", false);
						Logger.Log("Autostart disabled.");
					}
				}
				return true;
			}
			catch (Exception ex)
			{
				Logger.Log("Could not update autostart: " + ex.Message);
				ShowBalloon(L("设置失败", "Could not update"),
					L("写入开机启动项失败。", "Failed to write the startup entry."), ToolTipIcon.Error);
				return false;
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
			if (_aboutForm != null && !_aboutForm.IsDisposed)
			{
				_windows.BringToFront(_aboutForm.Handle);
				return;
			}

			string text = string.Join(Environment.NewLine, new[]
			{
				"Minimize Zotero To Tray " + _options.PluginVersion,
				L("托盘助手版本：", "Tray helper version: ") + Assembly.GetExecutingAssembly().GetName().Version.ToString(3),
				L("Zotero 进程 ID：", "Zotero PID: ") + _options.ZoteroPid,
				L("助手进程 ID：", "Helper PID: ") + _selfPid,
				L("热键：", "Hotkey: ") + (_hotkeyWindow.IsRegistered ? _hotkeySpec : L("未启用", "Inactive")),
				L("日志文件夹：", "Log folder: ") + Logger.Dir
			});
			bool highContrast = SystemInformation.HighContrast;
			TrayColors colors = new TrayColors(!highContrast && TrayColors.IsDark(false));
			Form form = new Form();
			form.SuspendLayout();
			form.Text = L("关于 Minimize Zotero To Tray", "About Minimize Zotero To Tray");
			form.StartPosition = FormStartPosition.CenterScreen;
			form.FormBorderStyle = FormBorderStyle.FixedDialog;
			form.MaximizeBox = false;
			form.ShowIcon = false;
			form.ClientSize = new Size(460, 212);
			form.Padding = new Padding(16);
			Font aboutFont = SystemFonts.MessageBoxFont;
			form.Font = aboutFont;
			form.Disposed += delegate
			{
				if (aboutFont != null)
				{
					aboutFont.Dispose();
				}
			};
			form.BackColor = highContrast ? SystemColors.Window : colors.Surface;
			form.ForeColor = highContrast ? SystemColors.WindowText : colors.Text;
			_aboutForm = form;
			form.FormClosed += delegate { _aboutForm = null; };
			TextBox diagnostics = new TextBox
			{
				Text = text,
				ReadOnly = true,
				Multiline = true,
				ScrollBars = ScrollBars.Vertical,
				BorderStyle = BorderStyle.None,
				Dock = DockStyle.Fill,
				BackColor = form.BackColor,
				ForeColor = form.ForeColor,
				AccessibleName = L("诊断信息", "Diagnostics")
			};
			FlowLayoutPanel actions = new FlowLayoutPanel
			{
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				FlowDirection = FlowDirection.RightToLeft,
				WrapContents = false,
				Dock = DockStyle.Bottom
			};
			Button close = CreateAboutButton(L("关闭", "Close"), colors);
			close.Click += delegate { form.Close(); };
			Button copy = CreateAboutButton(L("复制诊断信息", "Copy Diagnostics"), colors);
			copy.Click += delegate
			{
				try
				{
					Clipboard.SetText(text);
					copy.Text = L("已复制", "Copied");
				}
				catch (Exception ex)
				{
					Logger.Log("Could not copy diagnostics: " + ex.Message);
					ShowBalloon("Zotero", L("无法复制诊断信息。", "Could not copy diagnostics."), ToolTipIcon.Warning);
				}
			};
			actions.Controls.Add(close);
			actions.Controls.Add(copy);
			form.Controls.Add(diagnostics);
			form.Controls.Add(actions);
			form.CancelButton = close;
			form.AutoScaleDimensions = new SizeF(96f, 96f);
			form.AutoScaleMode = AutoScaleMode.Dpi;
			form.ResumeLayout(false);
			form.PerformAutoScale();
			form.ActiveControl = close;
			int dark = colors.Dark ? 1 : 0;
			if (NativeMethods.DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int)) != 0)
			{
				NativeMethods.DwmSetWindowAttribute(form.Handle, 19, ref dark, sizeof(int));
			}
			form.Show();
			form.Activate();
		}

		private static Button CreateAboutButton(string text, TrayColors colors)
		{
			Button button = new Button { Text = text, AutoSize = true, MinimumSize = new Size(88, 28) };
			if (colors.Dark)
			{
				button.FlatStyle = FlatStyle.Flat;
				button.BackColor = colors.Hover;
				button.ForeColor = colors.Text;
				button.FlatAppearance.BorderColor = colors.Border;
				button.FlatAppearance.MouseOverBackColor = colors.Border;
			}
			return button;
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

		private void Post(Action action)
		{
			lock (_uiQueueLock)
			{
				if (_exiting || _hotkeyWindow.Handle == IntPtr.Zero)
				{
					return;
				}
				_uiQueue.Enqueue(action);
				if (Interlocked.Exchange(ref _drainPosted, 1) == 0 && !PostDrainMessage())
				{
					// A full Windows message queue can reject the post. Retry off the UI thread.
					ThreadPool.QueueUserWorkItem(RetryDrainPost);
				}
			}
		}

		private bool PostDrainMessage()
		{
			return NativeMethods.PostMessage(_hotkeyWindow.Handle, HotkeyWindow.WmAppDrain, IntPtr.Zero, IntPtr.Zero);
		}

		private void RetryDrainPost(object state)
		{
			while (true)
			{
				lock (_uiQueueLock)
				{
					if (_exiting || _hotkeyWindow.Handle == IntPtr.Zero || PostDrainMessage())
					{
						return;
					}
				}
				Thread.Sleep(10);
			}
		}

		private void DrainUiQueue()
		{
			Interlocked.Exchange(ref _drainPosted, 0);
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
				using (Process parent = Process.GetProcessById(_options.ZoteroPid))
				{
					parent.WaitForExit();
				}
			}
			catch
			{
			}
			Post(OnParentExited);
		}

		private void OnParentExited()
		{
			_parentExited = true;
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
			// -profile and -datadir. Keep those arguments and clear the autostart marker.
			Logger.Log("Relaunching Zotero with its original arguments and no autostart marker.");
			WaitForProfileUnlock();
			Thread.Sleep(300);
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
			Stopwatch wait = Stopwatch.StartNew();
			while (wait.ElapsedMilliseconds < 10000)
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
				catch (IOException) {}
				catch (UnauthorizedAccessException) {}
				int remaining = 10000 - (int)wait.ElapsedMilliseconds;
				if (remaining > 0)
				{
					Thread.Sleep(Math.Min(100, remaining));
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

		private static void SplitCommandLine(string commandLine, string fallbackExe, out string exe, out string arguments)
		{
			exe = fallbackExe ?? "";
			arguments = "";
			if (string.IsNullOrWhiteSpace(commandLine))
			{
				return;
			}
			string trimmed = commandLine.Trim();
			if (trimmed[0] == '"')
			{
				int end = trimmed.IndexOf('"', 1);
				if (end > 1)
				{
					string candidate = trimmed.Substring(1, end - 1);
					exe = File.Exists(candidate) || string.IsNullOrEmpty(fallbackExe) || !File.Exists(fallbackExe)
						? candidate : fallbackExe;
					arguments = trimmed.Substring(end + 1).Trim();
					return;
				}
			}
			else
			{
				if (!string.IsNullOrEmpty(fallbackExe)
					&& trimmed.StartsWith(fallbackExe, StringComparison.OrdinalIgnoreCase)
					&& (trimmed.Length == fallbackExe.Length || char.IsWhiteSpace(trimmed[fallbackExe.Length])))
				{
					exe = fallbackExe;
					arguments = trimmed.Substring(fallbackExe.Length).Trim();
					return;
				}
				if (File.Exists(trimmed))
				{
					exe = trimmed;
					arguments = "";
					return;
				}
				for (int i = 0; i < trimmed.Length; i++)
				{
					if (!char.IsWhiteSpace(trimmed[i]))
					{
						continue;
					}
					string candidate = trimmed.Substring(0, i);
					if (File.Exists(candidate))
					{
						exe = candidate;
						arguments = trimmed.Substring(i + 1).Trim();
						return;
					}
				}
				// The executable may not be accessible, for example in an expandable Run value.
				int separator = trimmed.IndexOfAny(new char[] { ' ', '\t' });
				exe = separator < 0 ? trimmed : trimmed.Substring(0, separator);
				arguments = separator < 0 ? "" : trimmed.Substring(separator + 1).Trim();
				if (!string.IsNullOrEmpty(fallbackExe) && File.Exists(fallbackExe))
				{
					exe = fallbackExe;
				}
			}
		}

		private static bool HasAutostartFlag(string commandLine)
		{
			string exe;
			string arguments;
			SplitCommandLine(commandLine, null, out exe, out arguments);
			bool hasFlag;
			GetArgumentsWithoutAutostartFlag(arguments, out hasFlag);
			return hasFlag;
		}

		private static string StripAutostartFlag(string arguments)
		{
			bool hasFlag;
			List<string> remaining = GetArgumentsWithoutAutostartFlag(arguments, out hasFlag);
			return hasFlag ? string.Join(" ", remaining) : (arguments ?? "").Trim(' ', '\t');
		}

		private static string EnsureAutostartFlag(string arguments)
		{
			string remaining = StripAutostartFlag(arguments);
			return remaining.Length == 0 ? AutostartFlag : remaining + " " + AutostartFlag;
		}

		private static List<string> GetArgumentsWithoutAutostartFlag(string arguments, out bool hasFlag)
		{
			List<string> remaining = new List<string>();
			hasFlag = false;
			if (string.IsNullOrEmpty(arguments))
			{
				return remaining;
			}

			int index = 0;
			while (index < arguments.Length)
			{
				if (arguments[index] == ' ' || arguments[index] == '\t')
				{
					index++;
					continue;
				}

				int start = index;
				bool inQuotes = false;
				StringBuilder value = new StringBuilder();
				while (index < arguments.Length && (inQuotes || (arguments[index] != ' ' && arguments[index] != '\t')))
				{
					int slashStart = index;
					while (index < arguments.Length && arguments[index] == '\\')
					{
						index++;
					}
					int slashCount = index - slashStart;

					// Windows treats pairs of backslashes before a quote as literal backslashes.
					if (index < arguments.Length && arguments[index] == '"')
					{
						value.Append('\\', slashCount / 2);
						index++;
						if (slashCount % 2 != 0)
						{
							value.Append('"');
						}
						else if (inQuotes && index < arguments.Length && arguments[index] == '"')
						{
							value.Append('"');
							index++;
						}
						else
						{
							inQuotes = !inQuotes;
						}
						continue;
					}

					value.Append('\\', slashCount);
					if (index < arguments.Length && (inQuotes || (arguments[index] != ' ' && arguments[index] != '\t')))
					{
						value.Append(arguments[index++]);
					}
				}

				if (string.Equals(value.ToString(), AutostartFlag, StringComparison.OrdinalIgnoreCase))
				{
					hasFlag = true;
				}
				else
				{
					remaining.Add(arguments.Substring(start, index - start));
				}
			}
			return remaining;
		}

		private ProcessStartInfo BuildZoteroStartInfo()
		{
			string exe;
			string arguments;
			SplitCommandLine(_zoteroCommandLine, _options.ZoteroExe, out exe, out arguments);
			ProcessStartInfo psi = new ProcessStartInfo(exe);
			psi.Arguments = StripAutostartFlag(arguments);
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
				string commandLine = QueryProcessCommandLine(pid);
				if (!string.IsNullOrEmpty(commandLine))
				{
					Logger.Log("Read parent command line via NtQueryInformationProcess.");
					return commandLine;
				}
			}
			catch (EntryPointNotFoundException) {}
			Logger.Log("Native command line query unavailable; trying WMI.");
			return GetZoteroCommandLineFromWmi(pid);
		}

		private static string QueryProcessCommandLine(int pid)
		{
			const int processCommandLineInformation = 60;
			const int statusInfoLengthMismatch = unchecked((int)0xC0000004);
			const int statusBufferTooSmall = unchecked((int)0xC0000023);
			const int statusBufferOverflow = unchecked((int)0x80000005);
			IntPtr process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
			if (process == IntPtr.Zero)
			{
				return null;
			}
			try
			{
				int size = 1024;
				while (size <= 128 * 1024)
				{
					IntPtr buffer = Marshal.AllocHGlobal(size);
					try
					{
						int required;
						int status = NativeMethods.NtQueryInformationProcess(
							process, processCommandLineInformation, buffer, size, out required);
						if (status == statusInfoLengthMismatch || status == statusBufferTooSmall || status == statusBufferOverflow)
						{
							size = Math.Max(required, size * 2);
							continue;
						}
						if (status < 0)
						{
							return null;
						}
						NativeMethods.UNICODE_STRING result = (NativeMethods.UNICODE_STRING)
							Marshal.PtrToStructure(buffer, typeof(NativeMethods.UNICODE_STRING));
						long offset = result.Buffer.ToInt64() - buffer.ToInt64();
						if (result.Length == 0 || (result.Length & 1) != 0 || offset < 0 || offset > size - result.Length)
						{
							return null;
						}
						return Marshal.PtrToStringUni(result.Buffer, result.Length / 2);
					}
					finally
					{
						Marshal.FreeHGlobal(buffer);
					}
				}
			}
			finally
			{
				NativeMethods.CloseHandle(process);
			}
			return null;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static string GetZoteroCommandLineFromWmi(int pid)
		{
			try
			{
				using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
					"SELECT CommandLine FROM Win32_Process WHERE ProcessId = " + pid))
				using (ManagementObjectCollection results = searcher.Get())
				{
					foreach (ManagementObject item in results)
					{
						using (item)
						{
							object value = item["CommandLine"];
							if (value != null)
							{
								return value.ToString();
							}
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
			Logger.Log("Helper exiting.");
			DisposeResources();
			Application.Exit();
		}

		private void DisposeResources()
		{
			lock (_uiQueueLock)
			{
				if (_exiting)
				{
					return;
				}
				_exiting = true;
				_uiQueue.Clear();
			}
			try
			{
				_autoHideTimer.Dispose();
				_pendingTimer.Dispose();
				_selfTestTimer.Dispose();
				if (_hotkeyRetryTimer != null)
				{
					_hotkeyRetryTimer.Stop();
					_hotkeyRetryTimer.Dispose();
				}
				StopDisconnectSafetyTimer();
				_ipc.Stop();
				if (_aboutForm != null && !_aboutForm.IsDisposed)
				{
					_aboutForm.Close();
				}
				if (_fgHook != IntPtr.Zero)
				{
					NativeMethods.UnhookWinEvent(_fgHook);
					_fgHook = IntPtr.Zero;
				}
				_hotkeyWindow.Dispose();
				if (_tray != null)
				{
					_tray.Visible = false;
					_tray.Dispose();
					_tray = null;
				}
				if (_trayIcon != null)
				{
					_trayIcon.Dispose();
				}
				if (_menu != null)
				{
					_menu.Dispose();
				}
				if (_menuFont != null)
				{
					_menuFont.Dispose();
				}
			}
			catch (Exception ex)
			{
				Logger.Log("Error during exit: " + ex.Message);
			}
		}

	}

	internal sealed class TrayColors : ProfessionalColorTable
	{
		public readonly bool Dark;
		public readonly Color Surface;
		public readonly Color Text;
		public readonly Color DisabledText;
		public readonly Color Hover;
		public readonly Color Border;

		public TrayColors(bool dark)
		{
			Dark = dark;
			Surface = dark ? Color.FromArgb(39, 39, 39) : Color.FromArgb(250, 250, 250);
			Text = dark ? Color.FromArgb(245, 245, 245) : Color.FromArgb(28, 28, 28);
			DisabledText = dark ? Color.FromArgb(155, 155, 155) : Color.FromArgb(113, 113, 113);
			Hover = dark ? Color.FromArgb(58, 58, 58) : Color.FromArgb(235, 235, 235);
			Border = dark ? Color.FromArgb(75, 75, 75) : Color.FromArgb(212, 212, 212);
		}

		public override Color ToolStripDropDownBackground { get { return Surface; } }
		public override Color MenuBorder { get { return Border; } }

		public static bool IsDark(bool systemMenu)
		{
			const string path = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
			string preferred = systemMenu ? "SystemUsesLightTheme" : "AppsUseLightTheme";
			string fallback = systemMenu ? "AppsUseLightTheme" : "SystemUsesLightTheme";
			try
			{
				object value = Registry.GetValue(path, preferred, null) ?? Registry.GetValue(path, fallback, 1);
				return value is int && (int)value == 0;
			}
			catch (Exception)
			{
				return false;
			}
		}
	}

	internal sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
	{
		public readonly TrayColors Colors;

		public TrayMenuRenderer(TrayColors colors) : base(colors)
		{
			Colors = colors;
			RoundedEdges = false;
		}

		protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
		{
			// Keep the checkmark column on the same surface as the text.
		}

		protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
		{
			if (e.Item.Selected && e.Item.Enabled)
			{
				int inset = Math.Max(2, e.Item.Height / 8);
				using (Brush brush = new SolidBrush(Colors.Hover))
				{
					e.Graphics.FillRectangle(brush, inset, 0, e.Item.Width - inset * 2, e.Item.Height);
				}
			}
		}

		protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
		{
			e.TextColor = e.Item.Enabled ? Colors.Text : Colors.DisabledText;
			base.OnRenderItemText(e);
		}

		protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
		{
			int inset = Math.Max(8, e.Item.Height);
			using (Pen pen = new Pen(Colors.Border))
			{
				e.Graphics.DrawLine(pen, inset, e.Item.Height / 2, e.Item.Width - inset, e.Item.Height / 2);
			}
		}

		protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
		{
			Rectangle mark = e.ImageRectangle;
			float x = mark.Left + mark.Width / 2f;
			float y = e.Item.Height / 2f;
			float size = mark.Width / 4f;
			System.Drawing.Drawing2D.SmoothingMode smoothing = e.Graphics.SmoothingMode;
			e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
			using (Pen pen = new Pen(e.Item.Enabled ? Colors.Text : Colors.DisabledText, Math.Max(1.5f, size / 3f)))
			{
				pen.StartCap = pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
				pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
				e.Graphics.DrawLines(pen, new[]
				{
					new PointF(x - size, y), new PointF(x - size / 3f, y + size / 1.5f), new PointF(x + size, y - size / 1.5f)
				});
			}
			e.Graphics.SmoothingMode = smoothing;
		}
	}

	internal sealed class WindowManager
	{
		private readonly int _pid;
		private readonly List<IntPtr> _handles = new List<IntPtr>();
		private readonly Dictionary<IntPtr, bool> _maximized = new Dictionary<IntPtr, bool>();
		private readonly object _sync = new object();
		private IntPtr _lastActiveMainWindow;
		private IntPtr _preferencesWindow;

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
			if (!Int64.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw)
				|| raw <= 0 || (IntPtr.Size == 4 && raw > Int32.MaxValue))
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
			if (!Int64.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw)
				|| raw <= 0 || (IntPtr.Size == 4 && raw > Int32.MaxValue))
			{
				return;
			}
			IntPtr hwnd = new IntPtr(raw);
			lock (_sync)
			{
				_handles.Remove(hwnd);
				_maximized.Remove(hwnd);
				if (_lastActiveMainWindow == hwnd)
				{
					_lastActiveMainWindow = IntPtr.Zero;
				}
			}
		}

		public void Clear()
		{
			lock (_sync)
			{
				_handles.Clear();
				_maximized.Clear();
				_lastActiveMainWindow = IntPtr.Zero;
			}
		}

		private void PruneInvalid()
		{
			for (int i = _handles.Count - 1; i >= 0; i--)
			{
				if (!Util.IsValidHwnd(_handles[i]))
				{
					if (_lastActiveMainWindow == _handles[i])
					{
						_lastActiveMainWindow = IntPtr.Zero;
					}
					_maximized.Remove(_handles[i]);
					_handles.RemoveAt(i);
				}
			}
		}

		public void RememberForeground(IntPtr hwnd)
		{
			lock (_sync)
			{
				if (_handles.Contains(hwnd))
				{
					_lastActiveMainWindow = hwnd;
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

		public static bool IsTrayOrShellWindow(IntPtr hwnd, uint helperPid)
		{
			if (hwnd == IntPtr.Zero)
			{
				return true;
			}
			uint pid;
			NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
			if (helperPid != 0 && pid == helperPid)
			{
				return true;
			}
			StringBuilder className = new StringBuilder(256);
			NativeMethods.GetClassName(hwnd, className, className.Capacity);
			switch (className.ToString())
			{
				case "Shell_TrayWnd":
				case "Shell_SecondaryTrayWnd":
				case "NotifyIconOverflowWindow":
				case "TopLevelWindowForOverflowXamlIsland":
				case "TaskListThumbnailWnd":
				case "TrayNotifyWnd":
				case "Windows.UI.Core.CoreWindow":
				case "Xaml_WindowedPopupClass":
				case "XamlExplorerHostWindow":
				case "#32768":
					return true;
			}
			return false;
		}

		public bool IsForeground(IntPtr lastNonTrayForeground, uint helperPid)
		{
			IntPtr foreground = NativeMethods.GetForegroundWindow();
			IntPtr effective = IsTrayOrShellWindow(foreground, helperPid)
				? lastNonTrayForeground
				: foreground;
			if (effective == IntPtr.Zero || !Util.IsValidHwnd(effective))
			{
				return false;
			}
			uint fgPid;
			NativeMethods.GetWindowThreadProcessId(effective, out fgPid);
			if (fgPid != (uint)_pid)
			{
				return false;
			}
			lock (_sync)
			{
				PruneInvalid();
				foreach (IntPtr hwnd in _handles)
				{
					if (NativeMethods.IsWindowVisible(hwnd) && !NativeMethods.IsIconic(hwnd))
					{
						return true;
					}
				}
			}
			return false;
		}

		public bool AllVisibleAreIconic()
		{
			lock (_sync)
			{
				PruneInvalid();
				bool anyVisible = false;
				foreach (IntPtr hwnd in _handles)
				{
					if (NativeMethods.IsWindowVisible(hwnd))
					{
						anyVisible = true;
						if (!NativeMethods.IsIconic(hwnd))
						{
							return false;
						}
					}
				}
				return anyVisible;
			}
		}

		public void HideAll()
		{
			lock (_sync)
			{
				PruneInvalid();
				RememberForeground(NativeMethods.GetForegroundWindow());
				foreach (IntPtr hwnd in _handles)
				{
					if (!NativeMethods.IsWindowVisible(hwnd))
					{
						continue;
					}
					_maximized[hwnd] = NativeMethods.IsZoomed(hwnd) || RestoresMaximized(hwnd);
					NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
					Logger.Log("Hid window " + hwnd.ToString("X") + " (maximized=" + _maximized[hwnd] + ")");
				}
			}
		}

		public void ShowAll()
		{
			IntPtr target;
			lock (_sync)
			{
				PruneInvalid();
				if (_handles.Count == 0)
				{
					return;
				}
				target = _lastActiveMainWindow != IntPtr.Zero ? _lastActiveMainWindow : _handles[_handles.Count - 1];
				foreach (IntPtr hwnd in _handles)
				{
					if (hwnd != target)
					{
						RestoreWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
					}
				}
			}
			BringToFront(target);
		}

		private static bool RestoresMaximized(IntPtr hwnd)
		{
			if (!NativeMethods.IsIconic(hwnd))
			{
				return false;
			}
			NativeMethods.WINDOWPLACEMENT placement = new NativeMethods.WINDOWPLACEMENT();
			placement.Length = Marshal.SizeOf(typeof(NativeMethods.WINDOWPLACEMENT));
			return NativeMethods.GetWindowPlacement(hwnd, ref placement)
				&& (placement.Flags & NativeMethods.WPF_RESTORETOMAXIMIZED) != 0;
		}

		private void RestoreWindow(IntPtr hwnd, int normalCommand)
		{
			bool visible = NativeMethods.IsWindowVisible(hwnd);
			if (visible && !NativeMethods.IsIconic(hwnd))
			{
				return;
			}
			bool maximized;
			if (!_maximized.TryGetValue(hwnd, out maximized))
			{
				maximized = RestoresMaximized(hwnd);
			}
			_maximized.Remove(hwnd);
			int command = maximized ? NativeMethods.SW_MAXIMIZE : normalCommand;
			NativeMethods.ShowWindow(hwnd, command);
			Logger.Log("Showed window " + hwnd.ToString("X") + " (state=" + command + ")");
		}

		public void ShowPreferences(string value)
		{
			long raw;
			if (!long.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw)
				|| raw <= 0 || (IntPtr.Size == 4 && raw > Int32.MaxValue))
			{
				return;
			}
			IntPtr hwnd = new IntPtr(raw);
			uint pid;
			NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
			if (pid != (uint)_pid)
			{
				return;
			}
			RemoveHandle(value);
			_preferencesWindow = hwnd;
			BringToFront(hwnd);
		}

		public void Toggle(string clickMode, IntPtr lastNonTrayForeground, uint helperPid)
		{
			bool anyVisible = AnyVisible();
			if (!anyVisible || AllVisibleAreIconic())
			{
				ShowAll();
				return;
			}
			if (clickMode == "show")
			{
				BringToFront(FindBestWindow());
				return;
			}
			if (IsForeground(lastNonTrayForeground, helperPid))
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
				lock (_sync)
				{
					RestoreWindow(hwnd, NativeMethods.SW_RESTORE);
				}
				IntPtr foreground = NativeMethods.GetForegroundWindow();
				uint foregroundPid;
				uint foregroundThread = NativeMethods.GetWindowThreadProcessId(foreground, out foregroundPid);
				uint currentThread = NativeMethods.GetCurrentThreadId();
				bool attached = false;
				if (foregroundThread != 0 && foregroundThread != currentThread)
				{
					attached = NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);
				}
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
			if (!Util.IsValidHwnd(_preferencesWindow))
			{
				_preferencesWindow = IntPtr.Zero;
			}
			List<IntPtr> found = new List<IntPtr>();
			NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
			{
				if (hwnd == _preferencesWindow)
				{
					return true;
				}
				uint pid;
				NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
				if (pid != (uint)_pid)
				{
					return true;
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
				if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
				{
					return true;
				}
				bool isVisible = NativeMethods.IsWindowVisible(hwnd);
				bool isIconic = NativeMethods.IsIconic(hwnd);
				if (!isIconic)
				{
					NativeMethods.RECT rect;
					if (NativeMethods.GetWindowRect(hwnd, out rect))
					{
						if ((rect.Right - rect.Left) < 100 || (rect.Bottom - rect.Top) < 100)
						{
							return true;
						}
					}
				}
				string title = GetTitle(hwnd);
				if (string.IsNullOrEmpty(title))
				{
					return true;
				}
				if (!isVisible && !isIconic && !IsZoteroMainTitle(title))
				{
					return true;
				}
				if (IsAuxiliaryWindowTitle(title))
				{
					return true;
				}
				found.Add(hwnd);
				return true;
			}, IntPtr.Zero);

			lock (_sync)
			{
				PruneInvalid();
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

		private static bool IsZoteroMainTitle(string title)
		{
			return title.Equals("Zotero", StringComparison.OrdinalIgnoreCase)
				|| title.EndsWith(" - Zotero", StringComparison.OrdinalIgnoreCase)
				|| title.EndsWith(" — Zotero", StringComparison.OrdinalIgnoreCase);
		}

		private static bool IsAuxiliaryWindowTitle(string title)
		{
			if (IsZoteroMainTitle(title))
			{
				return false;
			}
			string lower = title.ToLowerInvariant();
			return lower.Contains("preferences")
				|| lower.Contains("settings")
				|| lower.Contains("about")
				|| lower.Contains("update")
				|| lower.Contains("add-ons")
				|| lower.Contains("addons")
				|| lower.Contains("error console")
				|| lower.Contains("hidden window")
				|| title.Contains("设置")
				|| title.Contains("首选项")
				|| title.Contains("关于")
				|| title.Contains("更新")
				|| title.Contains("附加组件")
				|| title.Contains("错误控制台");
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

		public IpcServer(Options options)
		{
			_options = options;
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
				ThreadPool.QueueUserWorkItem(delegate
				{
					PruneStaleInfoFiles();
					Logger.PruneOldLogs();
				});
			}
			catch (Exception ex)
			{
				Logger.Log("Could not start IPC server: " + ex);
			}
		}

		private void PruneStaleInfoFiles()
		{
			try
			{
				foreach (string file in Directory.EnumerateFiles(_options.IpcDir, "*.json"))
				{
					if (string.Equals(file, InfoFile, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}
					try
					{
						int pid;
						if (!TryReadZoteroPid(File.ReadAllText(file), out pid) || pid == _options.ZoteroPid)
						{
							continue;
						}
						bool running;
						try
						{
							using (Process process = Process.GetProcessById(pid))
							{
								running = !process.HasExited;
							}
						}
						catch (ArgumentException)
						{
							running = false;
						}
						if (!running)
						{
							File.Delete(file);
						}
					}
					catch (Exception ex)
					{
						Logger.Log("Could not prune IPC file " + file + ": " + ex.Message);
					}
				}
			}
			catch (Exception ex)
			{
				Logger.Log("Could not list stale IPC files: " + ex.Message);
			}
		}

		private static bool TryReadZoteroPid(string json, out int pid)
		{
			const string key = "\"zoteroPid\"";
			pid = 0;
			int index = json.IndexOf(key, StringComparison.Ordinal);
			if (index < 0)
			{
				return false;
			}
			int before = index - 1;
			while (before >= 0 && char.IsWhiteSpace(json[before])) before--;
			if (before < 0 || (json[before] != '{' && json[before] != ','))
			{
				return false;
			}
			index += key.Length;
			while (index < json.Length && char.IsWhiteSpace(json[index])) index++;
			if (index == json.Length || json[index++] != ':')
			{
				return false;
			}
			while (index < json.Length && char.IsWhiteSpace(json[index])) index++;
			int start = index;
			while (index < json.Length && json[index] >= '0' && json[index] <= '9') index++;
			int length = index - start;
			while (index < json.Length && char.IsWhiteSpace(json[index])) index++;
			return length > 0 && index < json.Length && (json[index] == ',' || json[index] == '}')
				&& int.TryParse(json.Substring(start, length), out pid) && pid > 0;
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
					+ "\"protocol\":2,"
					+ "\"shiftSequence\":true,"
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
					// Sample Shift on the socket thread before queuing other UI work.
					const string checkShift = "CHECK_SHIFT";
					if (string.Equals(line, checkShift, StringComparison.OrdinalIgnoreCase)
						|| line.StartsWith(checkShift + " ", StringComparison.OrdinalIgnoreCase))
					{
						string sequence = line.Substring(checkShift.Length).Trim();
						long parsed;
						if (sequence.Length > 0 && !long.TryParse(sequence, NumberStyles.None, CultureInfo.InvariantCulture, out parsed))
						{
							continue;
						}
						bool down = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
						lock (_clientLock)
						{
							if (_client == client)
							{
								Send("SHIFT_STATE " + (sequence.Length > 0 ? sequence + " " : "") + (down ? "1" : "0"));
							}
						}
					}
					else if (CommandReceived != null)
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
		internal const int WmAppDrain = 0x8001; // WM_APP + 1
		private const int HotkeyIdPrimary = 0x5A54;
		private const int HotkeyIdSecondary = 0x5A55;
		private int _activeHotkeyId;
		private uint _activeModifiers;
		private uint _activeVirtualKey;

		public event Action HotkeyPressed;
		public event Action DrainRequested;

		public bool IsRegistered
		{
			get { return _activeHotkeyId != 0; }
		}

		public HotkeyWindow()
		{
			CreateParams cp = new CreateParams();
			cp.Parent = new IntPtr(-3); // HWND_MESSAGE
			CreateHandle(cp);
		}

		public bool Register(string spec, out string error)
		{
			error = "";
			uint modifiers;
			uint virtualKey;
			if (!TryParse(spec, out modifiers, out virtualKey, out error))
			{
				return false;
			}
			if (IsRegistered && modifiers == _activeModifiers && virtualKey == _activeVirtualKey)
			{
				return true;
			}
			int nextId = _activeHotkeyId == HotkeyIdPrimary ? HotkeyIdSecondary : HotkeyIdPrimary;
			if (!NativeMethods.RegisterHotKey(Handle, nextId, modifiers | NativeMethods.MOD_NOREPEAT, virtualKey))
			{
				error = "the combination is already used by another application";
				return false;
			}
			Unregister();
			_activeHotkeyId = nextId;
			_activeModifiers = modifiers;
			_activeVirtualKey = virtualKey;
			return true;
		}

		public void Unregister()
		{
			if (IsRegistered)
			{
				NativeMethods.UnregisterHotKey(Handle, _activeHotkeyId);
				_activeHotkeyId = 0;
			}
		}

		protected override void WndProc(ref Message m)
		{
			if (m.Msg == WmHotkey && IsRegistered && m.WParam.ToInt32() == _activeHotkeyId)
			{
				if (HotkeyPressed != null)
				{
					HotkeyPressed();
				}
				return;
			}
			if (m.Msg == WmAppDrain)
			{
				if (DrainRequested != null)
				{
					DrainRequested();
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
		public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
		public const int SW_HIDE = 0;
		public const int SW_RESTORE = 9;
		public const int SW_MAXIMIZE = 3;
		public const int SW_SHOWNOACTIVATE = 4;
		public const int SW_MINIMIZE = 6;
		public const int WPF_RESTORETOMAXIMIZED = 0x0002;
		public const int VK_SHIFT = 0x10;
		public const int GWL_EXSTYLE = -20;
		public const int WS_EX_TOOLWINDOW = 0x00000080;
		public const uint GW_OWNER = 4;
		public const uint MOD_ALT = 0x0001;
		public const uint MOD_CONTROL = 0x0002;
		public const uint MOD_SHIFT = 0x0004;
		public const uint MOD_WIN = 0x0008;
		public const uint MOD_NOREPEAT = 0x4000;
		public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
		public const uint WINEVENT_OUTOFCONTEXT = 0x0000;

		public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
		public delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
			int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

		[StructLayout(LayoutKind.Sequential)]
		public struct UNICODE_STRING
		{
			public ushort Length;
			public ushort MaximumLength;
			public IntPtr Buffer;
		}

		[DllImport("kernel32.dll", SetLastError = true)]
		public static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

		[DllImport("kernel32.dll")]
		public static extern bool CloseHandle(IntPtr handle);

		[DllImport("ntdll.dll")]
		public static extern int NtQueryInformationProcess(
			IntPtr process, int informationClass, IntPtr buffer, int bufferSize, out int returnLength);

		[DllImport("user32.dll", SetLastError = true)]
		public static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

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
		public static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT placement);

		[DllImport("user32.dll")]
		public static extern short GetAsyncKeyState(int virtualKey);

		[DllImport("user32.dll")]
		public static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

		[DllImport("user32.dll")]
		public static extern bool SetProcessDPIAware();

		[DllImport("dwmapi.dll")]
		public static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int valueSize);

		[DllImport("user32.dll")]
		public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

		[DllImport("user32.dll")]
		public static extern bool SetForegroundWindow(IntPtr hWnd);

		[DllImport("user32.dll")]
		public static extern bool AllowSetForegroundWindow(uint processId);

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

		[DllImport("user32.dll")]
		public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

		[DllImport("user32.dll")]
		public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

		[StructLayout(LayoutKind.Sequential)]
		public struct RECT
		{
			public int Left;
			public int Top;
			public int Right;
			public int Bottom;
		}

		[StructLayout(LayoutKind.Sequential)]
		public struct WINDOWPLACEMENT
		{
			public int Length;
			public int Flags;
			public int ShowCmd;
			public Point MinPosition;
			public Point MaxPosition;
			public RECT NormalPosition;
		}

		[DllImport("user32.dll")]
		public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
			WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

		[DllImport("user32.dll")]
		public static extern bool UnhookWinEvent(IntPtr hWinEventHook);
	}
}
