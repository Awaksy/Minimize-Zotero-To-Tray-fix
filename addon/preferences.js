/* global Zotero, document, window, setTimeout, clearInterval, setInterval */

(function () {
	"use strict";

	const PREF = "extensions.zotero-in-tray.";
	const DEFAULT_HOTKEY = "Ctrl+Alt+Z";
	let initialized = false;
	let statusTimer = null;
	let savingHotkey = false;
	let restartingHelper = false;
	let lastHotkeyResult = null;

	function isZh() {
		try {
			return (Zotero.locale || "").toLowerCase().startsWith("zh");
		}
		catch (e) {
			return false;
		}
	}

	function t(zh, en) {
		return isZh() ? zh : en;
	}

	function get(key, fallback) {
		try {
			let value = Zotero.Prefs.get(PREF + key, true);
			return value === undefined || value === null ? fallback : value;
		}
		catch (e) {
			return fallback;
		}
	}

	function set(key, value) {
		try {
			Zotero.Prefs.set(PREF + key, value, true);
		}
		catch (e) {
			Zotero.debug("ZoteroInTray prefs: could not set " + key + ": " + e);
		}
	}

	function setLabel(id, text) {
		let el = document.getElementById(id);
		if (el) {
			el.setAttribute("label", text);
		}
	}

	function setText(id, text) {
		let el = document.getElementById(id);
		if (el) {
			el.textContent = text;
		}
	}

	function applyLanguage() {
		setText("heading-behavior", t("托盘行为", "Tray behaviour"));
		setText("close-hint", t("关闭 Zotero 主窗口时：", "When closing the main Zotero window:"));
		setLabel("close-tray", t("最小化到托盘", "Minimize to tray"));
		setLabel("close-quit", t("退出 Zotero", "Quit Zotero"));
		setLabel("close-ask", t("每次询问", "Ask every time"));
		setText("close-hint-2", t(
			"按住 Shift 再关闭窗口会直接退出 Zotero。",
			"Hold Shift while closing the window to quit Zotero."
		));
		setText("tray-click-hint", t("左键点击托盘图标时：", "When left-clicking the tray icon:"));
		setLabel("click-toggle", t("切换显示 / 隐藏", "Toggle show / hide"));
		setLabel("click-show", t("总是显示并置顶", "Always show and focus"));
		setLabel("startup-autohide", t("开机自动启动时隐藏到托盘", "Hide to tray when started with Windows"));
		setText("startup-autohide-hint", t(
			"仅电脑开机自动启动时静默收进托盘；手动打开或重启 Zotero 时保持正常显示。",
			"Only hides when launched automatically at Windows startup; manual launches and restarts stay visible."
		));
		setLabel("startup-autostart", t("开机自动启动 Zotero", "Start Zotero with Windows"));

		setText("heading-hotkey", t("全局热键", "Global hotkey"));
		setLabel("hotkey-clear", t("清除", "Clear"));
		setLabel("hotkey-reset", t("恢复默认", "Reset"));
		setText("hotkey-hint", t(
			"支持 Ctrl / Alt / Shift + 按键，或单独使用 F1–F24。Esc / Backspace / Delete 可清除热键。部分 Win 组合键由 Windows 保留。",
			"Use Ctrl / Alt / Shift + a key, or F1–F24 on their own. Esc / Backspace / Delete clears the shortcut. Windows may reserve some Win combinations."
		));
		let input = document.getElementById("hotkey-input");
		if (input) {
			input.setAttribute("aria-label", t("全局热键", "Global hotkey"));
			input.placeholder = t("请按下新的组合键…（Esc 清除）", "Press a new shortcut… (Esc to clear)");
		}

		setText("heading-menu", t("托盘菜单", "Tray menu"));
		setLabel("menu-sync", t("显示“立即同步”", "Show “Sync Now”"));
		setLabel("menu-lookup", t("显示“按标识符添加条目”", "Show “Add Item by Identifier”"));
		setLabel("menu-opendata", t("显示“打开数据文件夹”", "Show “Open Data Folder”"));

		setText("heading-diagnostics", t("诊断", "Diagnostics"));
		setLabel("restart-helper", t("重启托盘助手", "Restart tray helper"));
		setLabel("open-logs", t("打开日志文件夹", "Open log folder"));
		setLabel("open-data", t("打开数据文件夹", "Open data folder"));
		setText("safe-hint", t(
			"托盘助手未就绪时，插件不会拦截关闭按钮，也不会自动隐藏窗口。如果托盘图标或热键失效，仍可在 Zotero 中使用 Ctrl+Q 正常退出。",
			"If the tray helper is not ready, the plugin does not intercept the close button and does not auto-hide. You can always quit Zotero with Ctrl+Q."
		));
	}

	function setRadioValue(rg, value) {
		try {
			rg.value = value;
		}
		catch (e) {
			let radio = rg.querySelector('radio[value="' + value + '"]');
			if (radio) {
				radio.setAttribute("selected", "true");
			}
		}
	}

	function bindRadioGroup(id, key, fallback) {
		let rg = document.getElementById(id);
		if (!rg) {
			return;
		}
		setRadioValue(rg, get(key, fallback));
		rg.addEventListener("command", function () {
			set(key, rg.value || fallback);
		});
	}

	function syncAutohideEnabled() {
		let autostart = document.getElementById("startup-autostart");
		let disabled = !autostart || !autostart.checked;
		let autohide = document.getElementById("startup-autohide");
		if (autohide) {
			autohide.disabled = disabled;
		}
		let hint = document.getElementById("startup-autohide-hint");
		if (hint) {
			hint.classList.toggle("is-disabled", disabled);
		}
	}

	function loadValues() {
		bindRadioGroup("close-action", "closeAction", "tray");
		bindRadioGroup("tray-click", "tray.click", "toggle");

		bindCheckbox("startup-autostart", "startup.autostart", false);
		bindCheckbox("startup-autohide", "startup.autohide", false);
		let autostart = document.getElementById("startup-autostart");
		if (autostart) {
			autostart.addEventListener("command", syncAutohideEnabled);
		}
		syncAutohideEnabled();
		bindCheckbox("menu-sync", "tray.showSync", true);
		bindCheckbox("menu-lookup", "tray.showLookup", true);
		bindCheckbox("menu-opendata", "tray.showOpenData", true);

		let input = document.getElementById("hotkey-input");
		if (input) {
			showHotkey(get("hotkey", DEFAULT_HOTKEY));
			input.addEventListener("focus", function () {
				input.classList.add("is-recording");
				input.value = "";
			});
			input.addEventListener("blur", function () {
				input.classList.remove("is-recording");
				showHotkey(get("hotkey", DEFAULT_HOTKEY));
				updateStatus();
			});
			input.addEventListener("keydown", onHotkeyKeyDown);
		}

		let clear = document.getElementById("hotkey-clear");
		if (clear) {
			clear.addEventListener("command", function () {
				saveHotkey("");
			});
		}

		let reset = document.getElementById("hotkey-reset");
		if (reset) {
			reset.addEventListener("command", function () {
				saveHotkey(DEFAULT_HOTKEY);
			});
		}

		let restart = document.getElementById("restart-helper");
		if (restart) {
			restart.addEventListener("command", async function () {
				let plugin = Zotero.ZoteroInTray;
				if (restartingHelper || !plugin || !plugin.restartHelper) {
					return;
				}
				restartingHelper = true;
				restart.disabled = true;
				updateStatus();
				try {
					await plugin.restartHelper();
				}
				finally {
					restartingHelper = false;
					restart.disabled = false;
					updateStatus();
				}
			});
		}

		let logs = document.getElementById("open-logs");
		if (logs) {
			logs.addEventListener("command", function () {
				if (Zotero.ZoteroInTray && Zotero.ZoteroInTray.openLogs) {
					Zotero.ZoteroInTray.openLogs();
				}
			});
		}

		let data = document.getElementById("open-data");
		if (data) {
			data.addEventListener("command", function () {
				if (Zotero.ZoteroInTray && Zotero.ZoteroInTray.openDataFolder) {
					Zotero.ZoteroInTray.openDataFolder();
				}
			});
		}

		updateStatus();
		if (statusTimer) {
			clearInterval(statusTimer);
		}
		statusTimer = setInterval(updateStatus, 1000);
		window.addEventListener("unload", function () {
			if (statusTimer) {
				clearInterval(statusTimer);
				statusTimer = null;
			}
		}, { once: true });
	}

	function bindCheckbox(id, key, fallback) {
		let el = document.getElementById(id);
		if (!el) {
			return;
		}
		el.checked = !!get(key, fallback);
		el.addEventListener("command", function () {
			set(key, !!el.checked);
		});
	}

	function onHotkeyKeyDown(event) {
		let code = event.code || "";
		let hasModifier = event.ctrlKey || event.altKey || event.shiftKey || event.metaKey;
		let physicalKey = /^(?:Key[A-Z]|Digit[0-9])$/.test(code) ? code.slice(-1) : code;
		let normalized = normalizeKey(physicalKey) || normalizeKey(event.key);
		if (!hasModifier && normalized === "Tab") {
			return;
		}
		event.preventDefault();
		event.stopPropagation();

		if (savingHotkey || event.repeat || /^(Control|Alt|Shift|Meta)(Left|Right)?$/.test(code)
			|| /^(Control|Alt|Shift|Meta|AltGraph)$/.test(event.key)) {
			return;
		}
		if (!hasModifier && (normalized === "Esc" || normalized === "Backspace" || normalized === "Delete")) {
			saveHotkey("");
			return;
		}

		let parts = [];
		if (event.ctrlKey) parts.push("Ctrl");
		if (event.altKey) parts.push("Alt");
		if (event.shiftKey) parts.push("Shift");
		if (event.metaKey) parts.push("Win");

		if (!normalized) {
			setHotkeyStatus(t(
				"不支持该按键，请使用字母、数字、方向键或 F1–F24。",
				"Unsupported key. Please use letters, numbers, arrow keys, or F1–F24."
			), "error");
			return;
		}
		let isFunctionKey = /^F([1-9]|1[0-9]|2[0-4])$/.test(normalized);
		if (parts.length === 0 && !isFunctionKey) {
			setHotkeyStatus(t(
				"至少需要一个修饰键（Ctrl / Alt / Shift / Win）。",
				"At least one modifier (Ctrl / Alt / Shift / Win) is required."
			), "error");
			return;
		}
		saveHotkey(parts.concat(normalized).join("+"));
	}

	function normalizeKey(key) {
		if (!key) {
			return "";
		}
		if (key === " ") {
			return "Space";
		}
		if (key.length === 1) {
			return /^[a-zA-Z0-9]$/.test(key) ? key.toUpperCase() : "";
		}
		let map = {
			ArrowUp: "Up",
			ArrowDown: "Down",
			ArrowLeft: "Left",
			ArrowRight: "Right",
			Escape: "Esc",
			Space: "Space",
			PageUp: "PageUp",
			PageDown: "PageDown",
			Home: "Home",
			End: "End",
			Insert: "Insert",
			Delete: "Delete",
			Backspace: "Backspace",
			Tab: "Tab",
			Enter: "Enter",
			Pause: "Pause",
			PrintScreen: "PrintScreen",
			ScrollLock: "ScrollLock",
			NumLock: "NumLock",
			CapsLock: "CapsLock"
		};
		if (Object.prototype.hasOwnProperty.call(map, key)) {
			return map[key];
		}
		if (/^F([1-9]|1[0-9]|2[0-4])$/.test(key)) {
			return key;
		}
		return "";
	}

	function setHotkeyStatus(text, state) {
		let el = document.getElementById("hotkey-status");
		if (!el) {
			return;
		}
		el.textContent = text;
		el.classList.remove("is-error", "is-success");
		if (state === "error") {
			el.classList.add("is-error");
		}
		else if (state === "success") {
			el.classList.add("is-success");
		}
	}

	function formatHotkeyError(error) {
		if (!error) {
			return t("未知错误", "unknown error");
		}
		if (error === "the combination is already used by another application") {
			return t("该组合键已被其他程序占用", "already used by another application");
		}
		if (error === "timeout") {
			return t("托盘助手响应超时", "tray helper timed out");
		}
		if (error === "disconnected") {
			return t("托盘助手未连接", "tray helper is not connected");
		}
		if (error === "empty hotkey" || error === "invalid hotkey" || error === "missing key") {
			return t("热键格式无效", "invalid hotkey");
		}
		if (error.startsWith("unknown modifier")) {
			return t("不支持的修饰键", error);
		}
		if (error.startsWith("unknown key")) {
			return t("不支持的按键", error);
		}
		return error;
	}

	function showHotkey(value) {
		let input = document.getElementById("hotkey-input");
		if (input && !input.classList.contains("is-recording")) {
			input.value = value || t("（未设置）", "(not set)");
		}
	}

	async function saveHotkey(value) {
		if (savingHotkey) {
			return;
		}
		savingHotkey = true;
		let input = document.getElementById("hotkey-input");
		try {
			if (input && input.classList.contains("is-recording")) {
				input.blur();
			}
			showHotkey(value);
			await applyHotkey(value);
		}
		catch (e) {
			showHotkey(get("hotkey", DEFAULT_HOTKEY));
			setHotkeyStatus(t("热键保存失败。", "Could not save the hotkey."), "error");
			Zotero.logError(e);
		}
		finally {
			let plugin = Zotero.ZoteroInTray;
			lastHotkeyResult = plugin && plugin.getStatus ? plugin.getStatus().hotkeyStatus : null;
			savingHotkey = false;
		}
	}

	async function applyHotkey(value) {
		let plugin = Zotero.ZoteroInTray;
		if (!plugin || !plugin.setHotkey) {
			set("hotkey", value);
			setHotkeyStatus(value
				? t("已保存，将在托盘助手连接后生效。", "Saved. Will take effect when the tray helper connects.")
				: t("已清除全局热键。", "Global hotkey cleared."), "");
			return;
		}
		setHotkeyStatus(value
			? t("正在注册热键…", "Registering hotkey…")
			: t("正在清除热键…", "Clearing hotkey…"), "");
		let result = await plugin.setHotkey(value);
		if (result && result.pending) {
			setHotkeyStatus(value
				? t("已保存，将在托盘助手连接后生效。", "Saved. Will take effect when the tray helper connects.")
				: t("已清除全局热键。", "Global hotkey cleared."), "");
		}
		else if (result && result.ok) {
			setHotkeyStatus(value
				? t("已保存，立即生效。", "Saved and active immediately.")
				: t("已清除全局热键。", "Global hotkey cleared."), "success");
		}
		else {
			let activeHotkey = (result && typeof result.activeHotkey === "string")
				? result.activeHotkey
				: (get("hotkey", DEFAULT_HOTKEY) || "");
			showHotkey(activeHotkey);
			let msg = formatHotkeyError(result && result.error);
			setHotkeyStatus(
				activeHotkey
					? t(
						"热键注册失败（" + msg + "），已保留原热键 " + activeHotkey + "。",
						"Hotkey registration failed (" + msg + "). Kept previous hotkey " + activeHotkey + "."
					)
					: t(
						"热键注册失败（" + msg + "），请更换其他组合键。",
						"Hotkey registration failed (" + msg + "). Please choose another combination."
					),
				"error"
			);
		}
	}

	function syncThemeClass() {
		let root = document.getElementById("zotero-in-tray-pane");
		if (!root) {
			return;
		}
		try {
			let color = window.getComputedStyle(root).color || "";
			let match = color.match(/rgba?\((\d+),\s*(\d+),\s*(\d+)/);
			if (match) {
				let lum = 0.299 * Number(match[1]) + 0.587 * Number(match[2]) + 0.114 * Number(match[3]);
				root.classList.toggle("zit-dark", lum > 140);
			}
			else {
				root.classList.toggle("zit-dark", window.matchMedia("(prefers-color-scheme: dark)").matches);
			}
		}
		catch (e) {}
	}

	function updateStatus() {
		syncThemeClass();
		let autostartEl = document.getElementById("startup-autostart");
		if (autostartEl) {
			let autostartVal = !!get("startup.autostart", false);
			if (autostartEl.checked !== autostartVal) {
				autostartEl.checked = autostartVal;
				syncAutohideEnabled();
			}
		}
		let closeRg = document.getElementById("close-action");
		if (closeRg) {
			let closeVal = get("closeAction", "tray");
			if (closeRg.value !== closeVal) {
				setRadioValue(closeRg, closeVal);
			}
		}

		let el = document.getElementById("status-text");
		if (!el) {
			return;
		}
		let dot = document.getElementById("status-dot");
		if (restartingHelper) {
			if (dot) {
				dot.removeAttribute("data-state");
			}
			el.textContent = t("状态：正在重启托盘助手…", "Status: restarting tray helper…");
			return;
		}
		let plugin = Zotero.ZoteroInTray;
		if (!plugin || !plugin.getStatus) {
			if (dot) {
				dot.setAttribute("data-state", "disconnected");
			}
			el.textContent = t("状态：插件未初始化", "Status: plugin not initialised");
			return;
		}
		let status = plugin.getStatus();
		if (dot) {
			dot.setAttribute("data-state", status.connected ? "connected" : "disconnected");
		}
		if (status.connected) {
			let version = String(status.helperVersion || "").replace(/^(\d+\.\d+\.\d+)\.0$/, "$1");
			el.textContent = t(
				"状态：已连接（助手 PID " + status.helperPid + "，版本 " + version + "）",
				"Status: connected (helper PID " + status.helperPid + ", version " + version + ")"
			);
		}
		else {
			el.textContent = t(
				"状态：未连接" + (status.lastError ? "（" + status.lastError + "）" : ""),
				"Status: not connected" + (status.lastError ? " (" + status.lastError + ")" : "")
			);
		}

		let input = document.getElementById("hotkey-input");
		let result = status.hotkeyStatus;
		if (!savingHotkey && !(input && input.classList.contains("is-recording"))
			&& status.connected && result && !result.pending && result !== lastHotkeyResult) {
			let firstResult = lastHotkeyResult === null;
			lastHotkeyResult = result;
			showHotkey(status.hotkey);
			if (!result.ok) {
				let error = formatHotkeyError(result.error);
				setHotkeyStatus(t(
					"热键注册失败（" + error + "），请更换其他组合键。",
					"Hotkey registration failed (" + error + "). Please choose another combination."
				), "error");
			}
			else if (!firstResult) {
				setHotkeyStatus(result.hotkey
					? t("全局热键已生效。", "Global hotkey is active.")
					: t("全局热键已清除。", "Global hotkey cleared."), "success");
			}
		}
	}

	function init() {
		if (initialized) {
			return;
		}
		let root = document.getElementById("zotero-in-tray-pane");
		if (!root) {
			window.setTimeout(init, 100);
			return;
		}
		initialized = true;
		syncThemeClass();
		applyLanguage();
		loadValues();
	}

	if (document.readyState === "complete" || document.readyState === "interactive") {
		window.setTimeout(init, 0);
	}
	else {
		document.addEventListener("DOMContentLoaded", init, { once: true });
	}
})();
