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
	IPC_PROTOCOL: 2,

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
	helperCleanupTimer: null,
	_syncingAutostart: false,
	_settingHotkeyFromUI: false,
	lastHotkeyStatus: null,
	_hotkeyWaiters: [],
	_shownWaiters: [],
	_shiftQuery: null,
	_shiftSeq: 0,
	_textEncoder: null,
	_textDecoder: null,
	_connSeq: 0,
	allowAutoHide: false,

	isZh: function () {
		try {
			return (Zotero.locale || "").toLowerCase().startsWith("zh");
		}
		catch (e) {
			return false;
		}
	},

	t: function (zh, en) {
		return this.isZh() ? zh : en;
	},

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

	init: function ({ id, version, rootURI }, reason) {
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

		let appStartupReason = (typeof APP_STARTUP !== "undefined") ? APP_STARTUP : 1;
		this.allowAutoHide = (reason === undefined || reason === appStartupReason);
		try {
			if (Services.startup && Services.startup.getStartupInfo) {
				let startupInfo = Services.startup.getStartupInfo();
				if (startupInfo && startupInfo.process && (Date.now() - startupInfo.process.getTime()) > 60000) {
					this.allowAutoHide = false;
				}
			}
		}
		catch (e) {}

		try {
			this.pid = Services.appinfo.processID;
		}
		catch (e) {
			this.pid = 0;
		}

		this.log("Initializing " + this.version + " (Zotero PID " + this.pid + ")");
		Zotero.ZoteroInTray = this;

		this.migrateOldPrefs();
		this.registerPreferences();
		this.registerPrefObservers();
		this.registerQuitObservers();
		this.lockExistingWindows();

		this.startHelperInBackground();
	},

	startHelperInBackground: async function () {
		// A manually replaced XPI can still have old Add-on Manager metadata.
		// Use the packaged version when choosing the helper executable.
		try {
			let manifest = JSON.parse(await Zotero.File.getResourceAsync(this.rootURI + "manifest.json"));
			this.version = manifest.version;
		}
		catch (e) {
			this.log("Could not read packaged version: " + e);
		}

		if (this.isShuttingDown) {
			return;
		}

		try {
			await this.startHelper();
		}
		catch (e) {
			if (this.isShuttingDown) {
				return;
			}
			this.lastError = e && e.message ? e.message : String(e);
			this.log("Helper startup failed: " + this.lastError);
			try { Zotero.logError(e); }
			catch (logError) {}
			// Do not intercept close and do not auto-hide if the helper is not
			// available. This is the safety net for the old plugin's lockout bug.
			this.notify(
				"Minimize to Tray",
				this.t(
					"托盘助手未能启动，窗口将保持正常显示。可在插件设置中查看日志。",
					"The tray helper failed to start. Windows will stay visible. Check logs in plugin settings."
				)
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

		if (this.helperCleanupTimer) {
			clearTimeout(this.helperCleanupTimer);
			this.helperCleanupTimer = null;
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
		// line (including -profile / -datadir). Otherwise ask it cleanly via IPC
		// so it can remove its tray icon and IPC info file before exiting.
		if (!this.isRestarting) {
			this.sendRaw("SHUTDOWN_HELPER");
			try {
				if (!this.helperReady && this.helperProcess && this.helperProcess.isRunning) {
					this.helperProcess.kill();
				}
			}
			catch (e) {
				this.log("Could not stop the starting helper: " + e);
			}
		}
		this.closeConnection();
		this.helperProcess = null;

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
			let key = this.getPref("hotkey.key", "");
			if (!key) {
				return;
			}
			// The default 2.x shortcut does not indicate that the user chose it.
			let hasUserHotkey = Services.prefs.prefHasUserValue(this.PREF_BRANCH + "hotkey");
			if (!hasUserHotkey && /^[a-zA-Z0-9]$/.test(key)) {
				let parts = [];
				if (this.getPref("hotkey.ctrl", false)) parts.push("Ctrl");
				if (this.getPref("hotkey.alt", true)) parts.push("Alt");
				if (this.getPref("hotkey.shift", false)) parts.push("Shift");
				parts.push(key.toUpperCase());
				this.setPref("hotkey", parts.join("+"));
			}
			this.setPref("hotkey.key", "");
		}
		catch (e) {
			this.log("Pref migration failed: " + e);
		}
	},

	registerPreferences: function () {
		try {
			let label = this.t("托盘", "Minimize to Tray");
			Zotero.PreferencePanes.register({
				pluginID: this.id,
				paneID: this.prefPaneID,
				id: this.prefPaneID,
				label: label,
				src: this.rootURI + "preferences.xhtml",
				scripts: [this.rootURI + "preferences.js"],
				stylesheets: [this.rootURI + "preferences.css"],
				image: this.rootURI + "content/icons/tray-pane.svg"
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
			"startup.autohide",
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
				if (!this._settingHotkeyFromUI) {
					this.send("SET_HOTKEY_NOW " + (value || ""));
				}
				break;
			case "startup.autostart":
				if (!this._syncingAutostart) {
					this.send("SET_AUTOSTART " + (value ? "1" : "0"));
				}
				break;
			case "startup.autohide":
				this.send("SET_AUTOHIDE " + (value ? "1" : "0"));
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
				if (!this.isRestarting) {
					this.sendRaw("QUITTING");
				}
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
			let shiftDown = false;
			let onKey = (event) => { shiftDown = event.shiftKey; };
			let onBlur = () => { shiftDown = false; };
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
				self.handleCloseRequest(window, shiftDown || event.shiftKey);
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
				self.handleCloseRequest(window, shiftDown);
			};
			window.close = closeOverride;
			window.addEventListener("close", closeHandler, false);
			window.addEventListener("keydown", onKey, true);
			window.addEventListener("keyup", onKey, true);
			window.addEventListener("blur", onBlur, false);
			this.lockedWindows.set(window, { closeHandler, originalClose, onKey, onBlur });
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
			window.removeEventListener("keydown", info.onKey, true);
			window.removeEventListener("keyup", info.onKey, true);
			window.removeEventListener("blur", info.onBlur, false);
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
			this.t(
				"托盘助手正在启动，请稍候再关闭窗口；如需退出请按 Ctrl+Q。",
				"The tray helper is starting. Please wait before closing, or press Ctrl+Q to quit."
			)
		);
	},

	handleCloseRequest: async function (window, shiftDown) {
		let now = Date.now();
		if (now - this.lastCloseHandledAt < 400) {
			return;
		}
		this.lastCloseHandledAt = now;

		let action = this.getPref("closeAction", "tray");
		if (action !== "quit" && !shiftDown && this.helperReady) {
			shiftDown = await this.checkShift();
		}
		let locked = this.lockedWindows.get(window);
		if (!locked || window.closed || this.isQuitting || this.isShuttingDown) {
			return;
		}
		if (shiftDown) {
			this.quitZotero(false);
			return;
		}
		if (!this.helperReady) {
			locked.originalClose.call(window);
			return;
		}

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
				let checkState = { value: false };
				let index = ps.confirmEx(
					window,
					"Zotero",
					this.t("要最小化到托盘，还是退出 Zotero？", "Minimize Zotero to the system tray, or quit Zotero?"),
					flags,
					this.t("最小化到托盘", "Minimize to tray"),
					this.t("退出 Zotero", "Quit Zotero"),
					null,
					this.t("记住我的选择", "Remember my choice"),
					checkState
				);
				if (index === 0) {
					if (checkState.value) {
						this.setPref("closeAction", "tray");
					}
					this.send("HIDE");
				}
				else if (index === 1) {
					if (checkState.value) {
						this.setPref("closeAction", "quit");
					}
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

	checkShift: function () {
		if (this._shiftQuery) {
			return Promise.resolve(false);
		}
		let seq = String(++this._shiftSeq);
		return new Promise((resolve) => {
			let finish = (pressed) => {
				clearTimeout(timer);
				this._shiftQuery = null;
				resolve(pressed);
			};
			let timer = setTimeout(() => finish(false), 150);
			this._shiftQuery = { seq, finish };
			if (!this.send("CHECK_SHIFT " + seq)) {
				finish(false);
			}
		});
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
				this.sendRaw("QUIT_CANCELED");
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
		let meta = target.clone();
		meta.leafName += ".meta";
		let entry = "bin/ZoteroTrayHelper.exe";
		let isJar = this.rootURI.startsWith("jar:");
		let sourceURI = isJar ? this.rootURI.substring(4, this.rootURI.indexOf("!/")) : this.rootURI + entry;
		let fileHandler = Cc["@mozilla.org/network/protocol;1?name=file"]
			.getService(Ci.nsIFileProtocolHandler);
		let source = fileHandler.getFileFromURLSpec(sourceURI);
		let sourceMtime = source.lastModifiedTime;
		let sourceSize = source.fileSize;

		if (target.exists() && meta.exists()) {
			try {
				let stamp = JSON.parse(await Zotero.File.getContentsAsync(meta.path));
				if (stamp.sourcePath === source.path && stamp.sourceMtime === sourceMtime
					&& stamp.sourceSize === sourceSize && sourceMtime === source.lastModifiedTime
					&& sourceSize === source.fileSize && stamp.targetMtime === target.lastModifiedTime
					&& stamp.targetSize === target.fileSize) {
					this.helperPath = target.path;
					return target;
				}
			}
			catch (e) {
				// A missing or unreadable stamp is a cache miss.
			}
		}

		let bytes;
		if (isJar) {
			let zipReader = Cc["@mozilla.org/libjar/zip-reader;1"].createInstance(Ci.nsIZipReader);
			zipReader.open(source);
			try {
				if (!zipReader.hasEntry(entry)) {
					throw new Error("Helper not found inside the XPI");
				}
				bytes = this.readHelperBytes(zipReader.getInputStream(entry));
			}
			finally {
				zipReader.close();
			}
		}
		else {
			let stream = Cc["@mozilla.org/network/file-input-stream;1"].createInstance(Ci.nsIFileInputStream);
			stream.init(source, 0x01, 0o444, 0);
			bytes = this.readHelperBytes(stream);
		}

		let matches = false;
		if (target.exists() && target.fileSize === bytes.length) {
			try {
				matches = await Zotero.File.getBinaryContentsAsync(target.path) === bytes;
			}
			catch (e) {
				this.log("Could not verify cached helper: " + e);
			}
		}

		if (!matches) {
			this.extractHelper(target, bytes);
			target = target.clone();
		}
		try {
			if (sourceMtime === source.lastModifiedTime && sourceSize === source.fileSize) {
				await Zotero.File.putContentsAsync(meta.path, JSON.stringify({
					sourcePath: source.path, sourceMtime, sourceSize,
					targetMtime: target.lastModifiedTime, targetSize: target.fileSize
				}));
			}
		}
		catch (e) {
			this.log("Could not update helper cache metadata: " + e);
		}
		this.helperPath = target.path;
		return target;
	},

	readHelperBytes: function (stream) {
		let binary = Cc["@mozilla.org/binaryinputstream;1"].createInstance(Ci.nsIBinaryInputStream);
		binary.setInputStream(stream);
		try {
			let chunks = [];
			let available;
			while ((available = binary.available()) > 0) {
				chunks.push(binary.readBytes(available));
			}
			return chunks.join("");
		}
		finally {
			binary.close();
		}
	},

	extractHelper: function (target, bytes) {
		this.log("Extracting helper to " + target.path);
		let temp = target.clone();
		temp.leafName = target.leafName + ".tmp";
		temp.createUnique(Ci.nsIFile.NORMAL_FILE_TYPE, 0o755);
		let backup = null;
		try {
			let output = Cc["@mozilla.org/network/file-output-stream;1"].createInstance(Ci.nsIFileOutputStream);
			output.init(temp, 0x02 | 0x20, 0o755, 0);
			try {
				if (output.write(bytes, bytes.length) !== bytes.length) {
					throw new Error("Incomplete helper extraction");
				}
			}
			finally {
				output.close();
			}
			try {
				temp.moveTo(target.parent, target.leafName);
			}
			catch (e) {
				if (!target.isFile()) {
					throw e;
				}
				// A running Windows executable can be renamed even if it cannot be replaced.
				let backupName = target.leafName + ".old";
				let old = target.clone();
				old.leafName = backupName;
				if (old.exists()) {
					backupName += "-" + Date.now();
				}
				old = target.clone();
				old.moveTo(target.parent, backupName);
				backup = old;
				temp.moveTo(target.parent, target.leafName);
			}
		}
		catch (e) {
			if (backup && backup.path !== target.path && !target.exists()) {
				try {
					backup.moveTo(target.parent, target.leafName);
				}
				catch (restoreError) { this.log("Could not restore previous helper: " + restoreError); }
			}
			try { temp.remove(false); }
			catch (cleanupError) {}
			throw e;
		}
	},

	deferHelperCleanup: function (target) {
		if (this.helperCleanupTimer) {
			clearTimeout(this.helperCleanupTimer);
		}
		this.helperCleanupTimer = setTimeout(() => {
			this.helperCleanupTimer = null;
			if (!this.isShuttingDown) {
				this.cleanupOldHelpers(target);
			}
		}, 5000);
	},

	cleanupOldHelpers: function (current) {
		try {
			let dir = current.parent;
			let entries = dir.directoryEntries;
			let stale = [];
			while (entries.hasMoreElements()) {
				let entry = entries.getNext().QueryInterface(Ci.nsIFile);
				if (entry.leafName.startsWith("ZoteroTrayHelper-")
					&& /\.exe(?:\.old.*)?$/.test(entry.leafName)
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

	startHelper: async function (isRetry, replacePid) {
		if (this.isShuttingDown || this.helperStarting || this.helperReady) {
			return;
		}
		if (this.retryTimer) {
			clearTimeout(this.retryTimer);
			this.retryTimer = null;
		}
		this.helperStarting = true;
		try {
			let helperFile = await this.ensureHelperFile();
			if (this.isShuttingDown) {
				return;
			}
			this.deferHelperCleanup(helperFile);
			if (!helperFile.exists()) {
				throw new Error("Helper executable is missing");
			}

			let staleHelperPid = replacePid || 0;

			// First try an existing helper (plugin reload / re-enable).
			let info = await this.readIpcInfo();
			if (info) {
				if (info.zoteroPid === this.pid && info.helperPid !== replacePid && await this.connect(info)) {
					this.allowAutoHide = false;
					this.log("Reconnected to existing helper");
					return;
				}
				// A helper from a previous Zotero process (or an unresponsive one)
				// is an orphan; ask the new helper to replace it cleanly without
				// flashing a taskkill console window.
				if (info.helperPid) {
					staleHelperPid = info.helperPid;
				}
			}

			if (this.isShuttingDown) {
				return;
			}

			let autoHide = !isRetry && this.allowAutoHide;
			this.allowAutoHide = false;
			this.launchHelper(helperFile, staleHelperPid, autoHide);

			let launchedAt = Date.now();
			let deadline = launchedAt + 10000;
			let delay = 40;
			while (Date.now() < deadline) {
				await this.wait(Math.min(delay, deadline - Date.now()));
				if (this.isShuttingDown || this.helperReady) {
					return;
				}
				info = await this.readIpcInfo();
				if (this.isShuttingDown) {
					return;
				}
				let remaining = deadline - Date.now();
				if (remaining > 0 && info && info.zoteroPid === this.pid && info.helperPid !== staleHelperPid
					&& await this.connect(info, Math.min(5000, remaining))) {
					return;
				}
				let elapsed = Date.now() - launchedAt;
				delay = elapsed < 400 ? 25 : elapsed < 1500 ? 50 : 150;
			}
			throw new Error(this.t(
				"托盘助手没有在 10 秒内就绪",
				"The tray helper did not become ready within 10 seconds"
			));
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

	launchHelper: function (helperFile, replacePid, autoHide) {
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
			"--autohide=" + ((autoHide && this.getPref("startup.autohide", false)) ? "1" : "0"),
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
		if (replacePid && Number.isInteger(Number(replacePid)) && Number(replacePid) > 0) {
			args.push("--replace-pid=" + replacePid);
		}

		let launchedProcess = process;
		this.helperProcess = launchedProcess;
		process.runAsync(args, args.length, (subject, topic, data) => {
			this.log("Helper process exited (" + topic + ", " + data + ")");
			if (this.helperProcess !== launchedProcess) {
				return;
			}
			this.helperProcess = null;
			if (!this.isShuttingDown && !this.isQuitting && !this.helperReady) {
				this.closeConnection();
				this.scheduleHelperRetry();
			}
		});
	},

	restartHelper: async function () {
		this.log("Manual helper restart requested");
		if (this.retryTimer) {
			clearTimeout(this.retryTimer);
			this.retryTimer = null;
		}
		let oldPid = this.helperInfo && this.helperInfo.helperPid;
		this.sendRaw("SHUTDOWN_HELPER");
		this.closeConnection();
		this.helperProcess = null;
		this.helperReady = false;
		await this.wait(300);
		this.helperRestartCount = 0;
		try {
			await this.startHelper(true, oldPid || 0);
		}
		catch (e) {
			this.lastError = e && e.message ? e.message : String(e);
		}
	},

	// ---------------------------------------------------------------------
	// IPC
	// ---------------------------------------------------------------------

	connect: async function (info, timeout = 5000) {
		if (this.isShuttingDown) {
			return false;
		}
		try {
			this.closeConnection();
			let seq = ++this._connSeq;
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
			this._textDecoder = new TextDecoder("utf-8", { stream: true });

			let pump = Cc["@mozilla.org/network/input-stream-pump;1"].createInstance(Ci.nsIInputStreamPump);
			pump.init(input, 0, 0, true);
			let self = this;
			let listener = {
				onStartRequest: function () {},
				onStopRequest: function (request, statusCode) {
					if (self._connSeq !== seq) {
						return;
					}
					self.log("IPC stream stopped: " + statusCode);
					if (self.helperReady) {
						self.handleDisconnect();
					}
					else {
						self.closeConnection();
					}
				},
				onDataAvailable: function (request, stream, offset, count) {
					if (self._connSeq !== seq) {
						return;
					}
					try {
						let scriptable = Cc["@mozilla.org/scriptableinputstream;1"]
							.createInstance(Ci.nsIScriptableInputStream);
						scriptable.init(stream);
						let raw = scriptable.readBytes(count);
						let bytes = new Uint8Array(raw.length);
						for (let i = 0; i < raw.length; i++) {
							bytes[i] = raw.charCodeAt(i) & 0xff;
						}
						self.rxBuffer += self._textDecoder
							? self._textDecoder.decode(bytes, { stream: true })
							: raw;
						self.processRxBuffer();
					}
					catch (e) {
						self.log("IPC read error: " + e);
					}
				}
			};
			pump.asyncRead(listener, null);
			this.pump = pump;

			let ready = await new Promise((resolve) => {
				let timer = setTimeout(() => resolve(false), timeout);
				this.readyResolve = (ok) => {
					clearTimeout(timer);
					resolve(ok);
				};
				if (!this.sendRaw("HELLO " + info.token + " " + this.version)) {
					this.readyResolve(false);
				}
			});
			if (!ready || this._connSeq !== seq) {
				if (this._connSeq === seq) {
					this.log("Helper did not send READY");
					this.closeConnection();
				}
				return false;
			}
			if (info.protocol !== this.IPC_PROTOCOL || info.shiftSequence !== true) {
				// A same-version update can leave the previous helper running.
				this.sendRaw("SHUTDOWN_HELPER");
				this.closeConnection();
				return false;
			}

			if (this.retryTimer) {
				clearTimeout(this.retryTimer);
				this.retryTimer = null;
			}
			this.helperInfo = info;
			this.helperReady = true;
			this.helperFailed = false;
			this.helperRestartCount = 0;
			this.lastError = "";
			this.log("Helper connected (pid " + info.helperPid + ", port " + info.port + ")");

			this.sendRaw("SET_LANG " + (Zotero.locale || "en-US"));
			this.sendRaw("SET_AUTOHIDE " + (this.getPref("startup.autohide", false) ? "1" : "0"));
			this.sendRaw("SET_HOTKEY " + (this.getPref("hotkey", this.DEFAULT_HOTKEY) || ""));
			this.sendRaw("SET_MENU " + this.getMenuOptions());
			this.sendRaw("SET_CLICK " + this.getPref("tray.click", "toggle"));
			this.lockExistingWindows();
			this.syncMainWindows();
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
			case "AUTOSTART_CHANGED": {
				let enabled = argument === "1";
				if (this.getPref("startup.autostart", false) !== enabled) {
					this._syncingAutostart = true;
					try {
						this.setPref("startup.autostart", enabled);
					}
					finally {
						this._syncingAutostart = false;
					}
				}
				break;
			}
			case "HOTKEY_RESULT": {
				let ok = argument === "OK" || argument.startsWith("OK ");
				let payload = ok
					? (argument.length > 3 ? argument.substring(3).trim() : "")
					: (argument.startsWith("ERR ") ? argument.substring(4).trim() : argument);
				let status = {
					ok: ok,
					hotkey: ok ? payload : (this.getPref("hotkey", this.DEFAULT_HOTKEY) || ""),
					error: ok ? "" : payload
				};
				this.lastHotkeyStatus = status;
				let waiters = this._hotkeyWaiters.splice(0);
				for (let resolve of waiters) {
					try {
						resolve(status);
					}
					catch (e) {}
				}
				break;
			}
			case "WINDOW_SHOWN": {
				let waiters = this._shownWaiters.splice(0);
				for (let resolve of waiters) {
					try {
						resolve(true);
					}
					catch (e) {}
				}
				break;
			}
			case "SHIFT_STATE": {
				let [seq, state] = argument.split(" ");
				if (this._shiftQuery && this._shiftQuery.seq === seq && (state === "0" || state === "1")) {
					this._shiftQuery.finish(state === "1");
				}
				break;
			}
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
			if (!this._textEncoder) {
				this._textEncoder = new TextEncoder();
			}
			let bytes = this._textEncoder.encode(line + "\n");
			let raw = "";
			for (let i = 0; i < bytes.length; i++) {
				raw += String.fromCharCode(bytes[i]);
			}
			let offset = 0;
			while (offset < raw.length) {
				let written = this.output.write(raw.substring(offset), raw.length - offset);
				if (written <= 0) {
					break;
				}
				offset += written;
			}
			this.output.flush();
			return offset === raw.length;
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
		this._connSeq++;
		this.helperReady = false;
		if (this._shiftQuery) {
			this._shiftQuery.finish(false);
		}
		this.lastHotkeyStatus = null;
		let pendingReady = this.readyResolve;
		this.readyResolve = null;
		if (pendingReady) {
			try {
				pendingReady(false);
			}
			catch (e) {}
		}
		this._textDecoder = null;
		for (let resolve of this._hotkeyWaiters.splice(0)) {
			try {
				resolve({ ok: false, hotkey: this.getPref("hotkey", this.DEFAULT_HOTKEY), error: "disconnected" });
			}
			catch (e) {}
		}
		for (let resolve of this._shownWaiters.splice(0)) {
			try {
				resolve(false);
			}
			catch (e) {}
		}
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

	doSync: async function () {
		try {
			let sync = Zotero.Sync.Runner.sync();
			this.send("SYNC_STARTED");
			await sync;
		}
		catch (e) {
			this.log("Sync failed: " + e);
			if (!this.send("SYNC_FAILED")) {
				let message = e && e.message ? e.message : String(e);
				this.notify("Minimize to Tray", this.t("同步失败：" + message, "Sync failed: " + message));
			}
		}
	},

	doLookup: async function () {
		try {
			let windows = Zotero.getMainWindows();
			if (!windows.length) {
				return;
			}
			let win = windows.find((w) => w === Services.wm.getMostRecentWindow("navigator:browser")) || windows[0];
			if (this.helperReady) {
				await this.sendAndWait("SHOW", this._shownWaiters, 800, false, false);
			}
			for (let i = 0; i < 12; i++) {
				if (!win.document || !win.document.hidden) {
					break;
				}
				await this.wait(50);
			}
			win.focus();
			await this.wait(200);
			try {
				if (win.Zotero_Lookup && win.Zotero_Lookup.showPanel) {
					win.Zotero_Lookup.showPanel();
				}
			}
			catch (e) {
				this.log("Lookup panel failed: " + e);
			}
		}
		catch (e) {
			this.log("Lookup failed: " + e);
		}
	},

	sendAndWait: function (command, waiters, timeout, timeoutResult, sendFailedResult) {
		return new Promise((resolve) => {
			let finish = (result) => {
				clearTimeout(timer);
				let index = waiters.indexOf(finish);
				if (index !== -1) {
					waiters.splice(index, 1);
				}
				resolve(result);
			};
			let timer = setTimeout(() => finish(timeoutResult), timeout);
			waiters.push(finish);
			if (!this.send(command)) {
				finish(sendFailedResult);
			}
		});
	},

	setHotkey: async function (value) {
		let spec = value || "";
		let previousHotkey = this.getPref("hotkey", this.DEFAULT_HOTKEY) || "";
		if (!this.helperReady) {
			this._settingHotkeyFromUI = true;
			try {
				this.setPref("hotkey", spec);
				this.setPref("hotkey.key", "");
			}
			finally {
				this._settingHotkeyFromUI = false;
			}
			let status = { ok: true, pending: true, hotkey: spec, error: "" };
			this.lastHotkeyStatus = status;
			return status;
		}
		let result = await this.sendAndWait("SET_HOTKEY_NOW " + spec, this._hotkeyWaiters, 3000,
			{ ok: false, hotkey: spec, error: "timeout" },
			{ ok: false, hotkey: spec, error: "disconnected" });
		if (result && result.ok) {
			this._settingHotkeyFromUI = true;
			try {
				this.setPref("hotkey", spec);
				this.setPref("hotkey.key", "");
			}
			finally {
				this._settingHotkeyFromUI = false;
			}
			this.lastHotkeyStatus = { ok: true, hotkey: spec, error: "" };
			return { ok: true, hotkey: spec, error: "" };
		}
		let err = (result && result.error) || "timeout";
		this.lastHotkeyStatus = previousHotkey
			? { ok: true, hotkey: previousHotkey, error: "" }
			: { ok: false, hotkey: "", error: err };
		return {
			ok: false,
			hotkey: spec,
			activeHotkey: previousHotkey,
			error: err
		};
	},

	openPreferences: async function () {
		try {
			let win = await Zotero.Utilities.Internal.openPreferences(this.prefPaneID);
			for (let i = 0; i < 40 && !this.isShuttingDown; i++) {
				win = win || Services.wm.getMostRecentWindow("zotero:pref");
				if (win && win.closed) {
					return;
				}
				let doc = win && win.document;
				if (doc && doc.readyState === "complete" && doc.documentElement
					&& doc.documentElement.getAttribute("windowtype") === "zotero:pref") {
					let hex = this.getWindowNativeHandle(win);
					if (hex && this.send("SHOW_WINDOW " + hex)) {
						return;
					}
					if (!this.helperReady) {
						win.focus();
						return;
					}
				}
				await this.wait(50);
			}
			if (win && !win.closed && !this.isShuttingDown) {
				win.focus();
			}
		}
		catch (e) {
			this.log("Could not open preferences: " + e);
		}
	},

	openLogs: function () {
		if (this.helperReady && this.send("OPEN_LOGS")) {
			return;
		}
		try {
			let parent = this.getLocalAppDataDir();
			let logs = parent.clone();
			logs.append("logs");
			try {
				if (!logs.exists()) {
					logs.create(Ci.nsIFile.DIRECTORY_TYPE, 0o755);
				}
				logs.launch();
				return;
			}
			catch (e) { this.log("Could not open logs folder: " + e); }
			parent.launch();
		}
		catch (e) {
			this.log("Could not open ZoteroTray folder: " + e);
			this.notify("Minimize to Tray", this.t("无法打开日志文件夹。", "Could not open the log folder."));
		}
	},

	openDataFolder: function () {
		if (this.helperReady && this.send("OPEN_DATA")) {
			return;
		}
		try {
			let dir = Cc["@mozilla.org/file/local;1"].createInstance(Ci.nsIFile);
			dir.initWithPath(Zotero.DataDirectory.dir);
			dir.launch();
		}
		catch (e) {
			this.log("Could not open data folder: " + e);
			this.notify("Minimize to Tray", this.t("无法打开 Zotero 数据文件夹。", "Could not open the Zotero data folder."));
		}
	},

	getStatus: function () {
		return {
			connected: this.helperReady,
			helperPid: this.helperInfo ? this.helperInfo.helperPid : null,
			helperVersion: this.helperInfo ? this.helperInfo.version : null,
			helperPath: this.helperPath,
			hotkey: this.getPref("hotkey", this.DEFAULT_HOTKEY),
			hotkeyStatus: this.lastHotkeyStatus,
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

	getWindowNativeHandle: function (win) {
		try {
			let baseWindow = win && win.docShell && win.docShell.treeOwner
				? win.docShell.treeOwner.QueryInterface(Ci.nsIBaseWindow)
				: null;
			let handle = baseWindow && baseWindow.nativeHandle;
			if (!handle) {
				return "";
			}
			let hex = String(handle).trim().replace(/^0x/i, "");
			if (/^[0-9a-fA-F]+$/.test(hex) && !/^0+$/.test(hex)) {
				return hex;
			}
		}
		catch (e) {}
		return "";
	},

	syncMainWindows: function () {
		if (!this.helperReady) {
			return;
		}
		try {
			let windows = Zotero.getMainWindows();
			for (let win of windows) {
				let hex = this.getWindowNativeHandle(win);
				if (hex) {
					this.send("WINDOW_ADD " + hex);
				}
			}
			this.send("DISCOVER");
		}
		catch (e) {
			this.log("syncMainWindows failed: " + e);
		}
	},

	onMainWindowLoad: function (window) {
		this.log("Main window loaded");
		this.lockWindow(window);
		if (this.helperReady) {
			let hex = this.getWindowNativeHandle(window);
			if (hex) {
				this.send("WINDOW_ADD " + hex);
			}
			this.send("DISCOVER");
			setTimeout(() => {
				if (this.helperReady && !this.isShuttingDown) {
					this.syncMainWindows();
				}
			}, 300);
		}
	},

	onMainWindowUnload: function (window) {
		this.log("Main window unloaded");
		let hex = this.getWindowNativeHandle(window);
		this.unlockWindow(window);
		if (this.helperReady) {
			if (hex) {
				this.send("WINDOW_REMOVE " + hex);
			}
			else if (!this.isQuitting && !this.isShuttingDown) {
				this.send("DISCOVER");
			}
		}
	}
};

function install() {
	ZoteroInTray.log("Install event");
}

function uninstall() {
	ZoteroInTray.log("Uninstall event");
}

function startup({ id, version, rootURI }, reason) {
	ZoteroInTray.init({ id, version, rootURI }, reason);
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
