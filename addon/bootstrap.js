// Minimize Zotero To Tray 2.0
//
// A rewrite of the original plugin focused on:
//  - native, stable tray behaviour on Zotero 7–10 / Windows 10–11
//  - Quit and Restart directly from the tray menu
//  - no js-ctypes inside Zotero (all Win32 work lives in the helper)
//  - a stable helper path, a single helper per Zotero process, and no
//    phantom tray icons after a crash or restart
//  - safe auto-hide: the window is only hidden after the helper handshake
//
// The helper is a small .NET Framework WinForms executable shipped inside
// the XPI. It owns the tray icon, global hotkey and window show/hide, and
// talks to this bootstrap script over a loopback TCP socket protected by a
// random per-session token.

var ZoteroInTray = {
	id: null,
	version: null,
	rootURI: null,
	pid: 0,

	PREF_BRANCH: "extensions.zotero-in-tray.",
	DEFAULT_HOTKEY: "Ctrl+Alt+Z",

	// Runtime state
	helperPath: null,
	helperInfo: null,
	helperProcess: null,
	transport: null,
	input: null,
	output: null,
	pump: null,
	rxBuffer: "",
	helperReady: false,
	helperStarting: false,
	helperRestartCount: 0,
	isQuitting: false,
	isRestarting: false,
	isShuttingDown: false,
	lastError: "",
	lastCloseHandledAt: 0,
	initTime: 0,
	helperFailed: false,
	_lastStartupNotice: 0,
	prefObserverSymbols: [],
	quitObserver: null,
	prefPaneID: "zotero-in-tray-prefs",
	lockedWindows: new Map(),
	retryTimer: null,

	log: function (msg) {
		try {
			if (typeof Zotero !== "undefined" && Zotero.debug) {
				Zotero.debug("ZoteroInTray: " + msg);
			}
			else {
				console.log("ZoteroInTray: " + msg);
			}
		}
		catch (e) {}
	},

	// ---------------------------------------------------------------------
	// Lifecycle
	// ---------------------------------------------------------------------

	init: async function ({ id, version, rootURI }) {
		this.id = id;
		this.version = version;
		this.rootURI = rootURI;
		this.isShuttingDown = false;
		this.isQuitting = false;
		this.isRestarting = false;
		this.helperReady = false;
		this.helperStarting = false;
		this.helperFailed = false;
		this.lastError = "";
		this.rxBuffer = "";
		this.initTime = Date.now();
		this.lockedWindows = new Map();
		this.prefObserverSymbols = [];

		try {
			this.pid = Services.appinfo.processID;
		}
		catch (e) {
			this.pid = 0;
		}

		// A manually replaced XPI can still have old Add-on Manager metadata.
		// Use the packaged version when choosing the helper executable.
		try {
			let manifest = JSON.parse(await Zotero.File.getResourceAsync(this.rootURI + "manifest.json"));
			this.version = manifest.version;
		}
		catch (e) {
			this.log("Could not read packaged version: " + e);
		}

		this.log("Initializing " + this.version + " (Zotero PID " + this.pid + ")");
		Zotero.ZoteroInTray = this;

		this.migrateOldPrefs();
		this.registerPreferences();
		this.registerPrefObservers();
		this.registerQuitObservers();
		this.lockExistingWindows();

		try {
			await this.startHelper();
		}
		catch (e) {
			this.lastError = e && e.message ? e.message : String(e);
			this.log("Helper startup failed: " + this.lastError);
			Zotero.logError(e);
			// Do not intercept close and do not auto-hide if the helper is not
			// available. This is the safety net for the old plugin's lockout bug.
			this.notify(
				"Minimize to Tray",
				"托盘助手未能启动，窗口将保持正常显示。可在插件设置中查看日志。"
			);
		}
	},

	cleanup: function () {
		this.log("Cleaning up");
		this.isShuttingDown = true;
		this.isQuitting = true;

		if (this.retryTimer) {
			clearTimeout(this.retryTimer);
			this.retryTimer = null;
		}

		this.unregisterPrefObservers();
		this.unregisterQuitObservers();

		try {
			Zotero.PreferencePanes.unregister(this.prefPaneID);
		}
		catch (e) {}

		for (let window of Array.from(this.lockedWindows.keys())) {
			this.unlockWindow(window);
		}

		// On a restart the helper must outlive this process: it watches the
		// Zotero process exit and relaunches Zotero with the original command
		// line (including -profile / -datadir). On a normal quit it can go.
		if (!this.isRestarting) {
			this.sendRaw("SHUTDOWN_HELPER");
		}
		this.closeConnection();

		if (this.helperProcess && !this.isRestarting) {
			try {
				this.helperProcess.kill();
			}
			catch (e) {}
			this.helperProcess = null;
		}

		if (Zotero.ZoteroInTray === this) {
			delete Zotero.ZoteroInTray;
		}
	},

	// ---------------------------------------------------------------------
	// Preferences
	// ---------------------------------------------------------------------

	getPref: function (key, fallback) {
		try {
			let value = Zotero.Prefs.get(this.PREF_BRANCH + key, true);
			return value === undefined || value === null ? fallback : value;
		}
		catch (e) {
			return fallback;
		}
	},

	setPref: function (key, value) {
		try {
			Zotero.Prefs.set(this.PREF_BRANCH + key, value, true);
		}
		catch (e) {
			this.log("Could not set pref " + key + ": " + e);
		}
	},

	migrateOldPrefs: function () {
		try {
			let hotkey = this.getPref("hotkey", "");
			if (!hotkey) {
				let ctrl = this.getPref("hotkey.ctrl", false);
				let alt = this.getPref("hotkey.alt", true);
				let shift = this.getPref("hotkey.shift", false);
				let key = this.getPref("hotkey.key", "");
				if (key && /^[a-zA-Z0-9]$/.test(key)) {
					let parts = [];
					if (ctrl) parts.push("Ctrl");
					if (alt) parts.push("Alt");
					if (shift) parts.push("Shift");
					parts.push(key.toUpperCase());
					hotkey = parts.join("+");
					this.setPref("hotkey", hotkey);
				}
			}
		}
		catch (e) {
			this.log("Pref migration failed: " + e);
		}
	},

	registerPreferences: function () {
		try {
			let label = "Minimize to Tray";
			try {
				if ((Zotero.locale || "").toLowerCase().startsWith("zh")) {
					label = "托盘";
				}
			}
			catch (e) {}
			Zotero.PreferencePanes.register({
				pluginID: this.id,
				paneID: this.prefPaneID,
				id: this.prefPaneID,
				label: label,
				src: this.rootURI + "preferences.xhtml",
				scripts: [this.rootURI + "preferences.js"],
				stylesheets: [this.rootURI + "preferences.css"],
				image: this.rootURI + "content/icons/favicon.png"
			}).catch((e) => {
				this.log("Preferences pane registration failed: " + e);
			});
			this.log("Preferences pane registered");
		}
		catch (e) {
			this.log("Could not register preferences pane: " + e);
		}
	},

	registerPrefObservers: function () {
		let watched = [
			"hotkey",
			"startup.autostart",
			"tray.click",
			"tray.showSync",
			"tray.showLookup",
			"tray.showOpenData"
		];
		for (let key of watched) {
			try {
				let symbol = Zotero.Prefs.registerObserver(
					this.PREF_BRANCH + key,
					(value) => this.onPrefChanged(key, value),
					true
				);
				this.prefObserverSymbols.push(symbol);
			}
			catch (e) {
				this.log("Could not observe pref " + key + ": " + e);
			}
		}
	},

	unregisterPrefObservers: function () {
		for (let symbol of this.prefObserverSymbols) {
			try {
				Zotero.Prefs.unregisterObserver(symbol);
			}
			catch (e) {}
		}
		this.prefObserverSymbols = [];
	},

	onPrefChanged: function (key, value) {
		if (!this.helperReady) {
			return;
		}
		switch (key) {
			case "hotkey":
				this.send("SET_HOTKEY " + (value || ""));
				break;
			case "startup.autostart":
				this.send("SET_AUTOSTART " + (value ? "1" : "0"));
				break;
			case "tray.click":
				this.send("SET_CLICK " + (value || "toggle"));
				break;
			case "tray.showSync":
			case "tray.showLookup":
			case "tray.showOpenData":
				this.send("SET_MENU " + this.getMenuOptions());
				break;
		}
	},

	getMenuOptions: function () {
		let click = this.getPref("tray.click", "toggle");
		return "sync=" + (this.getPref("tray.showSync", true) ? 1 : 0)
			+ ",lookup=" + (this.getPref("tray.showLookup", true) ? 1 : 0)
			+ ",opendata=" + (this.getPref("tray.showOpenData", true) ? 1 : 0)
			+ ",click=" + click;
	},

	// ---------------------------------------------------------------------
	// Quit interception
	// ---------------------------------------------------------------------

	registerQuitObservers: function () {
		this.quitObserver = (subject, topic, data) => {
			if (topic === "quit-application-requested") {
				this.isQuitting = true;
				for (let window of Array.from(this.lockedWindows.keys())) {
					this.unlockWindow(window);
				}
				this.sendRaw("QUITTING");
			}
			else if (topic === "quit-application-aborted") {
				this.isQuitting = false;
				this.isRestarting = false;
				this.lockExistingWindows();
				this.sendRaw("QUIT_CANCELED");
			}
		};
		try {
			Services.obs.addObserver(this.quitObserver, "quit-application-requested");
			Services.obs.addObserver(this.quitObserver, "quit-application-aborted");
		}
		catch (e) {
			this.log("Could not register quit observers: " + e);
		}
	},

	unregisterQuitObservers: function () {
		if (!this.quitObserver) {
			return;
		}
		try {
			Services.obs.removeObserver(this.quitObserver, "quit-application-requested");
			Services.obs.removeObserver(this.quitObserver, "quit-application-aborted");
		}
		catch (e) {}
		this.quitObserver = null;
	},

	lockExistingWindows: function () {
		try {
			for (let window of Zotero.getMainWindows()) {
				this.lockWindow(window);
			}
		}
		catch (e) {
			this.log("Could not lock existing windows: " + e);
		}
	},

	lockWindow: function (window) {
		if (!window || this.lockedWindows.has(window)) {
			return;
		}
		try {
			let self = this;
			let originalClose = window.close;
			let closeHandler = function (event) {
				if (self.isQuitting || self.isShuttingDown) {
					return;
				}
				if (event.target !== window) {
					return;
				}
				if (!self.helperReady) {
					if (self.shouldHoldCloseDuringStartup()) {
						event.preventDefault();
						event.stopPropagation();
						self.notifyStartupPending();
					}
					// Otherwise let the close through: the helper is missing
					// and keeping the window would trap the user.
					return;
				}
				event.preventDefault();
				event.stopPropagation();
				self.handleCloseRequest(window, event);
			};
			let closeOverride = function () {
				if (self.isQuitting || self.isShuttingDown) {
					return originalClose.apply(window, arguments);
				}
				if (!self.helperReady) {
					if (self.shouldHoldCloseDuringStartup()) {
						self.notifyStartupPending();
						return;
					}
					return originalClose.apply(window, arguments);
				}
				self.handleCloseRequest(window, null);
			};
			window.close = closeOverride;
			window.addEventListener("close", closeHandler, false);
			this.lockedWindows.set(window, { closeHandler, originalClose, closeOverride });
			this.log("Intercepting close for main window");
		}
		catch (e) {
			this.log("Could not intercept window close: " + e);
		}
	},

	unlockWindow: function (window) {
		let info = this.lockedWindows.get(window);
		if (!info) {
			return;
		}
		try {
			window.removeEventListener("close", info.closeHandler, false);
			window.close = info.originalClose;
		}
		catch (e) {}
		this.lockedWindows.delete(window);
	},

	shouldHoldCloseDuringStartup: function () {
		if (this.helperFailed) {
			return false;
		}
		return (Date.now() - this.initTime) < 30000;
	},

	notifyStartupPending: function () {
		let now = Date.now();
		if (now - this._lastStartupNotice < 5000) {
			return;
		}
		this._lastStartupNotice = now;
		this.notify(
			"Minimize to Tray",
			"托盘助手正在启动，请稍候再关闭窗口；如需退出请按 Ctrl+Q。"
		);
	},

	handleCloseRequest: function (window, event) {
		let now = Date.now();
		if (now - this.lastCloseHandledAt < 400) {
			return;
		}
		this.lastCloseHandledAt = now;

		if (event && event.shiftKey) {
			this.quitZotero(false);
			return;
		}

		let action = this.getPref("closeAction", "tray");
		if (action === "quit") {
			this.quitZotero(false);
			return;
		}
		if (action === "ask") {
			try {
				let ps = Services.prompt;
				let flags = ps.BUTTON_TITLE_IS_STRING * ps.BUTTON_POS_0
					+ ps.BUTTON_TITLE_IS_STRING * ps.BUTTON_POS_1
					+ ps.BUTTON_TITLE_CANCEL * ps.BUTTON_POS_2;
				let index = ps.confirmEx(
					window,
					"Zotero",
					"要最小化到托盘，还是退出 Zotero？",
					flags,
					"最小化到托盘",
					"退出 Zotero",
					null,
					null,
					{}
				);
				if (index === 0) {
					this.send("HIDE");
				}
				else if (index === 1) {
					this.quitZotero(false);
				}
			}
			catch (e) {
				this.log("Close prompt failed: " + e);
				this.send("HIDE");
			}
			return;
		}
		this.send("HIDE");
	},

	quitZotero: function (restart) {
		if (this.isQuitting) {
			return;
		}
		this.isQuitting = true;
		this.isRestarting = !!restart;
		this.log(restart ? "Restarting Zotero" : "Quitting Zotero");
		this.sendRaw(restart ? "RESTARTING" : "QUITTING");
		for (let window of Array.from(this.lockedWindows.keys())) {
			this.unlockWindow(window);
		}
		try {
			if (restart && !this.helperReady) {
				// No helper to supervise the relaunch; fall back to Zotero's
				// own restart, which may lose custom -profile/-datadir args.
				this.log("Helper unavailable; falling back to eRestart");
				Zotero.Utilities.Internal.quit(true);
			}
			else {
				// Always quit normally. On restart the helper watches the
				// process exit and starts Zotero with its original command line.
				Zotero.Utilities.Internal.quit(false);
			}
		}
		catch (e) {
			this.log("Zotero.Utilities.Internal.quit failed: " + e);
			try {
				let flags = Services.startup.eAttemptQuit;
				if (restart && !this.helperReady) {
					flags |= Services.startup.eRestart;
				}
				Services.startup.quit(flags);
			}
			catch (e2) {
				this.log("Services.startup.quit failed: " + e2);
				this.isQuitting = false;
				this.isRestarting = false;
				this.lockExistingWindows();
			}
		}
	},

	// ---------------------------------------------------------------------
	// Helper lifecycle
	// ---------------------------------------------------------------------

	getLocalAppDataDir: function () {
		try {
			let dir = Services.dirsvc.get("LocalAppData", Ci.nsIFile);
			dir.append("ZoteroTray");
			return dir;
		}
		catch (e) {
			let dir = Services.dirsvc.get("ProfD", Ci.nsIFile);
			dir.append("ZoteroTray");
			return dir;
		}
	},

	getHelperFile: function () {
		let dir = this.getLocalAppDataDir();
		dir.append("bin");
		if (!dir.exists()) {
			dir.create(Ci.nsIFile.DIRECTORY_TYPE, 0o755);
		}
		let file = dir.clone();
		file.append("ZoteroTrayHelper-" + this.version + ".exe");
		return file;
	},

	ensureHelperFile: async function () {
		let target = this.getHelperFile();
		let bytes;
		if (this.rootURI.startsWith("jar:")) {
			let jarPath = this.rootURI.substring(4);
			let bang = jarPath.indexOf("!");
			if (bang >= 0) {
				jarPath = jarPath.substring(0, bang);
			}
			let fileHandler = Cc["@mozilla.org/network/protocol;1?name=file"]
				.getService(Ci.nsIFileProtocolHandler);
			let xpiFile = fileHandler.getFileFromURLSpec(jarPath);
			let zipReader = Cc["@mozilla.org/libjar/zip-reader;1"].createInstance(Ci.nsIZipReader);
			zipReader.open(xpiFile);
			try {
				let entry = "bin/ZoteroTrayHelper.exe";
				if (!zipReader.hasEntry(entry)) {
					throw new Error("Helper not found inside the XPI");
				}
				let stream = zipReader.getInputStream(entry);
				let binary = Cc["@mozilla.org/binaryinputstream;1"].createInstance(Ci.nsIBinaryInputStream);
				binary.setInputStream(stream);
				bytes = binary.readBytes(binary.available());
				binary.close();
			}
			finally {
				zipReader.close();
			}
		}
		else {
			let source = this.rootURI + "bin/ZoteroTrayHelper.exe";
			let fileHandler = Cc["@mozilla.org/network/protocol;1?name=file"]
				.getService(Ci.nsIFileProtocolHandler);
			let sourceFile = fileHandler.getFileFromURLSpec(source);
			if (!sourceFile.exists()) {
				throw new Error("Helper not found in the plugin directory");
			}
			let stream = Cc["@mozilla.org/network/file-input-stream;1"].createInstance(Ci.nsIFileInputStream);
			stream.init(sourceFile, 0x01, 0o444, 0);
			let binary = Cc["@mozilla.org/binaryinputstream;1"].createInstance(Ci.nsIBinaryInputStream);
			binary.setInputStream(stream);
			bytes = binary.readBytes(binary.available());
			binary.close();
		}

		if (target.exists() && target.fileSize === bytes.length) {
			try {
				if (await Zotero.File.getBinaryContentsAsync(target.path) === bytes) {
					this.helperPath = target.path;
					return target;
				}
			}
			catch (e) {
				this.log("Could not verify cached helper: " + e);
			}
		}

		this.log("Extracting helper to " + target.path);
		let temp = target.clone();
		temp.leafName = target.leafName + ".tmp";
		if (temp.exists()) {
			temp.remove(false);
		}
		let output = Cc["@mozilla.org/network/file-output-stream;1"].createInstance(Ci.nsIFileOutputStream);
		output.init(temp, 0x02 | 0x08 | 0x20, 0o755, 0);
		output.write(bytes, bytes.length);
		output.close();
		if (target.exists()) {
			target.remove(false);
		}
		temp.moveTo(target.parent, target.leafName);
		this.helperPath = target.path;
		this.cleanupOldHelpers(target);
		return target;
	},

	cleanupOldHelpers: function (current) {
		try {
			let dir = current.parent;
			let entries = dir.directoryEntries;
			let stale = [];
			while (entries.hasMoreElements()) {
				let entry = entries.getNext().QueryInterface(Ci.nsIFile);
				if (entry.leafName.startsWith("ZoteroTrayHelper-")
					&& entry.leafName.endsWith(".exe")
					&& entry.leafName !== current.leafName) {
					stale.push(entry);
				}
			}
			for (let file of stale) {
				try {
					file.remove(false);
				}
				catch (e) {}
			}
		}
		catch (e) {}
	},

	getIpcDir: function () {
		let dir = this.getLocalAppDataDir();
		dir.append("ipc");
		if (!dir.exists()) {
			try {
				dir.create(Ci.nsIFile.DIRECTORY_TYPE, 0o755);
			}
			catch (e) {}
		}
		return dir;
	},

	getIpcFile: function () {
		let file = this.getIpcDir();
		file.append(this.pid + ".json");
		return file;
	},

	readIpcInfo: async function () {
		try {
			let file = this.getIpcFile();
			if (!file.exists()) {
				return null;
			}
			let text = await Zotero.File.getContentsAsync(file.path);
			let info = JSON.parse(text);
			if (!info || !info.port || !info.token) {
				return null;
			}
			return info;
		}
		catch (e) {
			return null;
		}
	},

	startHelper: async function (isRetry) {
		if (this.isShuttingDown || this.helperStarting) {
			return;
		}
		this.helperStarting = true;
		try {
			let helperFile = await this.ensureHelperFile();
			if (!helperFile.exists()) {
				throw new Error("Helper executable is missing");
			}

			// First try an existing helper (plugin reload / re-enable).
			let info = await this.readIpcInfo();
			if (info) {
				if (info.zoteroPid === this.pid && await this.connect(info)) {
					this.log("Reconnected to existing helper");
					return;
				}
				// A helper from a previous Zotero process is an orphan; remove it
				// so it cannot leave a second icon in the tray.
				if (info.helperPid && info.zoteroPid !== this.pid) {
					this.killProcess(info.helperPid);
				}
				else if (info.helperPid) {
					this.killProcess(info.helperPid);
				}
			}

			this.launchHelper(helperFile);

			for (let i = 0; i < 40; i++) {
				await this.wait(250);
				if (this.isShuttingDown) {
					return;
				}
				info = await this.readIpcInfo();
				if (info && info.zoteroPid === this.pid) {
					if (await this.connect(info)) {
						return;
					}
				}
			}
			throw new Error("托盘助手没有在 10 秒内就绪");
		}
		catch (e) {
			this.lastError = e && e.message ? e.message : String(e);
			this.log("startHelper failed: " + this.lastError);
			if (!isRetry) {
				this.scheduleHelperRetry();
			}
			throw e;
		}
		finally {
			this.helperStarting = false;
		}
	},

	scheduleHelperRetry: function () {
		if (this.isShuttingDown || this.retryTimer) {
			return;
		}
		if (this.helperRestartCount >= 3) {
			this.helperFailed = true;
			this.log("Giving up on helper restart after 3 attempts");
			return;
		}
		this.helperRestartCount++;
		this.retryTimer = setTimeout(async () => {
			this.retryTimer = null;
			if (this.isShuttingDown) {
				return;
			}
			try {
				await this.startHelper(true);
			}
			catch (e) {
				this.scheduleHelperRetry();
			}
		}, 5000);
	},

	launchHelper: function (helperFile) {
		this.log("Launching helper: " + helperFile.path);
		let process = Cc["@mozilla.org/process/util;1"].createInstance(Ci.nsIProcess);
		process.init(helperFile);

		let localAppData = this.getLocalAppDataDir();
		let logDir = localAppData.clone();
		logDir.append("logs");

		let zoteroExe = "";
		try {
			zoteroExe = Services.dirsvc.get("XREExeF", Ci.nsIFile).path;
		}
		catch (e) {}

		let dataDir = "";
		try {
			dataDir = Zotero.DataDirectory.dir;
		}
		catch (e) {}

		let lang = "en-US";
		try {
			lang = Zotero.locale || Services.locale.appLocaleAsBCP47;
		}
		catch (e) {}

		let args = [
			"--pid=" + this.pid,
			"--autohide=" + (this.getPref("startup.autohide", false) ? "1" : "0"),
			"--hotkey=" + (this.getPref("hotkey", this.DEFAULT_HOTKEY) || ""),
			"--lang=" + lang,
			"--zotero-exe=" + zoteroExe,
			"--data-dir=" + dataDir,
			"--profile-dir=" + (Zotero.Profile.dir || ""),
			"--log-dir=" + logDir.path,
			"--ipc-dir=" + this.getIpcDir().path,
			"--show-sync=" + (this.getPref("tray.showSync", true) ? "1" : "0"),
			"--show-lookup=" + (this.getPref("tray.showLookup", true) ? "1" : "0"),
			"--show-opendata=" + (this.getPref("tray.showOpenData", true) ? "1" : "0"),
			"--click=" + this.getPref("tray.click", "toggle"),
			"--version=" + this.version
		];

		this.helperProcess = process;
		process.runAsync(args, args.length, (subject, topic, data) => {
			this.log("Helper process exited (" + topic + ", " + data + ")");
			this.helperProcess = null;
			if (!this.isShuttingDown && !this.isQuitting) {
				this.helperReady = false;
				this.closeConnection();
				this.scheduleHelperRetry();
			}
		});
	},

	killProcess: function (pid) {
		if (!pid) {
			return;
		}
		try {
			let taskkill = Cc["@mozilla.org/file/local;1"].createInstance(Ci.nsIFile);
			taskkill.initWithPath("C:\\Windows\\System32\\taskkill.exe");
			if (!taskkill.exists()) {
				return;
			}
			let process = Cc["@mozilla.org/process/util;1"].createInstance(Ci.nsIProcess);
			process.init(taskkill);
			let args = ["/PID", String(pid), "/F"];
			process.runAsync(args, args.length, () => {});
			this.log("Asked taskkill to remove stale helper PID " + pid);
		}
		catch (e) {
			this.log("Could not kill stale helper: " + e);
		}
	},

	restartHelper: async function () {
		this.log("Manual helper restart requested");
		let oldPid = this.helperInfo && this.helperInfo.helperPid;
		this.sendRaw("SHUTDOWN_HELPER");
		this.closeConnection();
		this.helperReady = false;
		await this.wait(700);
		if (oldPid) {
			this.killProcess(oldPid);
			await this.wait(300);
		}
		this.helperRestartCount = 0;
		try {
			await this.startHelper(true);
		}
		catch (e) {
			this.lastError = e && e.message ? e.message : String(e);
		}
	},

	// ---------------------------------------------------------------------
	// IPC
	// ---------------------------------------------------------------------

	connect: async function (info) {
		try {
			this.closeConnection();
			let socketService = Cc["@mozilla.org/network/socket-transport-service;1"]
				.getService(Ci.nsISocketTransportService);
			let transport = socketService.createTransport(
				[],
				"127.0.0.1",
				Number(info.port),
				null,
				null
			);
			transport.setTimeout(Ci.nsISocketTransport.TIMEOUT_CONNECT, 3);
			let input = transport.openInputStream(0, 0, 0);
			let output = transport.openOutputStream(0, 0, 0);
			this.transport = transport;
			this.input = input;
			this.output = output;
			this.rxBuffer = "";

			let readyResolve;
			let readyPromise = new Promise((resolve) => { readyResolve = resolve; });
			this.readyResolve = readyResolve;

			let pump = Cc["@mozilla.org/network/input-stream-pump;1"].createInstance(Ci.nsIInputStreamPump);
			pump.init(input, 0, 0, true);
			let self = this;
			let listener = {
				onStartRequest: function () {},
				onStopRequest: function (request, statusCode) {
					self.log("IPC stream stopped: " + statusCode);
					self.handleDisconnect();
				},
				onDataAvailable: function (request, stream, offset, count) {
					try {
						let scriptable = Cc["@mozilla.org/scriptableinputstream;1"]
							.createInstance(Ci.nsIScriptableInputStream);
						scriptable.init(stream);
						self.rxBuffer += scriptable.read(count);
						self.processRxBuffer();
					}
					catch (e) {
						self.log("IPC read error: " + e);
					}
				}
			};
			pump.asyncRead(listener, null);
			this.pump = pump;

			this.sendRaw("HELLO " + info.token + " " + this.version);
			let ready = await Promise.race([
				readyPromise,
				this.wait(5000).then(() => false)
			]);
			if (!ready) {
				this.log("Helper did not send READY");
				this.closeConnection();
				return false;
			}

			this.helperInfo = info;
			this.helperReady = true;
			this.helperFailed = false;
			this.helperRestartCount = 0;
			this.lastError = "";
			this.log("Helper connected (pid " + info.helperPid + ", port " + info.port + ")");

			this.sendRaw("SET_LANG " + (Zotero.locale || "en-US"));
			this.sendRaw("SET_HOTKEY " + (this.getPref("hotkey", this.DEFAULT_HOTKEY) || ""));
			this.sendRaw("SET_MENU " + this.getMenuOptions());
			this.sendRaw("SET_CLICK " + this.getPref("tray.click", "toggle"));
			this.sendRaw("SET_AUTOSTART " + (this.getPref("startup.autostart", false) ? "1" : "0"));
			this.lockExistingWindows();
			return true;
		}
		catch (e) {
			this.log("IPC connect failed: " + e);
			this.closeConnection();
			return false;
		}
	},

	processRxBuffer: function () {
		let index;
		while ((index = this.rxBuffer.indexOf("\n")) >= 0) {
			let line = this.rxBuffer.substring(0, index).replace(/\r$/, "").trim();
			this.rxBuffer = this.rxBuffer.substring(index + 1);
			if (line) {
				this.handleHelperLine(line);
			}
		}
	},

	handleHelperLine: function (line) {
		let space = line.indexOf(" ");
		let command = (space >= 0 ? line.substring(0, space) : line).toUpperCase();
		let argument = space >= 0 ? line.substring(space + 1).trim() : "";
		this.log("Helper says: " + line);

		switch (command) {
			case "READY":
				if (this.readyResolve) {
					this.readyResolve(true);
					this.readyResolve = null;
				}
				break;
			case "AUTOSTART_STATE":
			case "AUTOSTART_CHANGED":
				this.setPref("startup.autostart", argument === "1");
				break;
			case "QUIT":
				this.quitZotero(false);
				break;
			case "RESTART":
				this.quitZotero(true);
				break;
			case "SYNC":
				this.doSync();
				break;
			case "LOOKUP":
				this.doLookup();
				break;
			case "OPEN_PREFS":
				this.openPreferences();
				break;
			case "PONG":
				break;
			default:
				this.log("Unknown helper command: " + line);
		}
	},

	sendRaw: function (line) {
		if (!this.output) {
			return false;
		}
		try {
			let data = line + "\n";
			this.output.write(data, data.length);
			this.output.flush();
			return true;
		}
		catch (e) {
			this.log("IPC write failed: " + e);
			return false;
		}
	},

	send: function (line) {
		if (!this.helperReady) {
			return false;
		}
		return this.sendRaw(line);
	},

	closeConnection: function () {
		this.helperReady = false;
		this.readyResolve = null;
		try {
			if (this.output) {
				this.output.close();
			}
		}
		catch (e) {}
		try {
			if (this.input) {
				this.input.close();
			}
		}
		catch (e) {}
		try {
			if (this.transport) {
				this.transport.close(Components.results.NS_OK);
			}
		}
		catch (e) {}
		this.output = null;
		this.input = null;
		this.transport = null;
		this.pump = null;
	},

	handleDisconnect: function () {
		if (!this.helperReady && !this.output) {
			return;
		}
		this.log("Helper connection lost");
		this.helperReady = false;
		this.closeConnection();
		if (!this.isShuttingDown && !this.isQuitting) {
			this.scheduleHelperRetry();
		}
	},

	// ---------------------------------------------------------------------
	// Actions requested by the tray
	// ---------------------------------------------------------------------

	doSync: function () {
		try {
			Zotero.Sync.Runner.sync();
		}
		catch (e) {
			this.log("Sync failed: " + e);
			this.notify("Minimize to Tray", "同步启动失败：" + e.message);
		}
	},

	doLookup: function () {
		try {
			let windows = Zotero.getMainWindows();
			if (!windows.length) {
				return;
			}
			let win = windows[0];
			win.focus();
			setTimeout(() => {
				try {
					if (win.Zotero_Lookup && win.Zotero_Lookup.showPanel) {
						win.Zotero_Lookup.showPanel();
					}
				}
				catch (e) {
					this.log("Lookup panel failed: " + e);
				}
			}, 200);
		}
		catch (e) {
			this.log("Lookup failed: " + e);
		}
	},

	openPreferences: function () {
		try {
			Zotero.Utilities.Internal.openPreferences(this.prefPaneID);
		}
		catch (e) {
			this.log("Could not open preferences: " + e);
		}
	},

	openLogs: function () {
		this.send("OPEN_LOGS");
	},

	openDataFolder: function () {
		this.send("OPEN_DATA");
	},

	getStatus: function () {
		return {
			connected: this.helperReady,
			helperPid: this.helperInfo ? this.helperInfo.helperPid : null,
			helperVersion: this.helperInfo ? this.helperInfo.version : null,
			helperPath: this.helperPath,
			hotkey: this.getPref("hotkey", this.DEFAULT_HOTKEY),
			logDir: (() => {
				try {
					let dir = this.getLocalAppDataDir();
					dir.append("logs");
					return dir.path;
				}
				catch (e) {
					return "";
				}
			})(),
			lastError: this.lastError
		};
	},

	notify: function (title, text) {
		try {
			let pw = new Zotero.ProgressWindow({ closeOnClick: true });
			pw.changeHeadline(title);
			pw.addDescription(text);
			pw.show();
			pw.startCloseTimer(7000);
		}
		catch (e) {
			this.log("Notification failed: " + e);
		}
	},

	wait: function (ms) {
		return new Promise((resolve) => setTimeout(resolve, ms));
	},

	// ---------------------------------------------------------------------
	// Window callbacks
	// ---------------------------------------------------------------------

	onMainWindowLoad: function (window) {
		this.log("Main window loaded");
		this.lockWindow(window);
		if (this.helperReady) {
			// The helper discovers windows by PID; nothing else to send.
		}
	},

	onMainWindowUnload: function (window) {
		this.log("Main window unloaded");
		this.unlockWindow(window);
	}
};

function install() {
	ZoteroInTray.log("Install event");
}

function uninstall() {
	ZoteroInTray.log("Uninstall event");
}

function startup({ id, version, rootURI }) {
	return ZoteroInTray.init({ id, version, rootURI });
}

function shutdown() {
	ZoteroInTray.cleanup();
}

function onMainWindowLoad({ window }) {
	ZoteroInTray.onMainWindowLoad(window);
}

function onMainWindowUnload({ window }) {
	ZoteroInTray.onMainWindowUnload(window);
}
