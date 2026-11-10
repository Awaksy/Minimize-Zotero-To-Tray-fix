/* global Zotero, document, window, setTimeout, clearInterval, setInterval */

(function () {
	"use strict";

	const PREF = "extensions.zotero-in-tray.";
	const DEFAULT_HOTKEY = "Ctrl+Alt+Z";
	let initialized = false;
	let statusTimer = null;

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
		setLabel("startup-autohide", t("启动时自动隐藏到托盘", "Hide to tray on startup"));
		setLabel("startup-autostart", t("开机自动启动 Zotero", "Start Zotero with Windows"));

		setText("heading-hotkey", t("全局热键", "Global hotkey"));
		setLabel("hotkey-clear", t("清除", "Clear"));
		setLabel("hotkey-reset", t("恢复默认", "Reset"));
		setText("hotkey-hint", t(
			"点击输入框后按下新的组合键。至少需要一个修饰键（Ctrl / Alt / Shift / Win）。",
			"Click the field and press a new combination. At least one modifier (Ctrl / Alt / Shift / Win) is required."
		));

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

	function loadValues() {
		let rg = document.getElementById("close-action");
		if (rg) {
			let value = get("closeAction", "tray");
			try {
				rg.value = value;
			}
			catch (e) {
				let radio = rg.querySelector('radio[value="' + value + '"]');
				if (radio) {
					radio.setAttribute("selected", "true");
				}
			}
			rg.addEventListener("command", function () {
				set("closeAction", rg.value || "tray");
			});
		}

		bindCheckbox("startup-autohide", "startup.autohide", false);
		bindCheckbox("startup-autostart", "startup.autostart", false);
		bindCheckbox("menu-sync", "tray.showSync", true);
		bindCheckbox("menu-lookup", "tray.showLookup", true);
		bindCheckbox("menu-opendata", "tray.showOpenData", true);

		let input = document.getElementById("hotkey-input");
		if (input) {
			input.value = get("hotkey", DEFAULT_HOTKEY) || t("（未设置）", "(not set)");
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
			restart.addEventListener("command", function () {
				if (Zotero.ZoteroInTray && Zotero.ZoteroInTray.restartHelper) {
					setText("status-text", t("状态：正在重启托盘助手…", "Status: restarting tray helper…"));
					Zotero.ZoteroInTray.restartHelper().then(updateStatus);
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
		event.preventDefault();
		event.stopPropagation();

		let key = event.key;
		if (key === "Escape" || key === "Backspace" || key === "Delete") {
			saveHotkey("");
			return;
		}
		if (key === "Control" || key === "Alt" || key === "Shift" || key === "Meta") {
			return;
		}

		let parts = [];
		if (event.ctrlKey) parts.push("Ctrl");
		if (event.altKey) parts.push("Alt");
		if (event.shiftKey) parts.push("Shift");
		if (event.metaKey) parts.push("Win");

		let normalized = normalizeKey(key);
		if (!normalized) {
			return;
		}
		let isFunctionKey = /^F([1-9]|1[0-9]|2[0-4])$/.test(normalized);
		if (parts.length === 0 && !isFunctionKey) {
			setText("hotkey-status", t(
				"至少需要一个修饰键（Ctrl / Alt / Shift / Win）。",
				"At least one modifier (Ctrl / Alt / Shift / Win) is required."
			));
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
			return key.toUpperCase();
		}
		let map = {
			ArrowUp: "Up",
			ArrowDown: "Down",
			ArrowLeft: "Left",
			ArrowRight: "Right",
			Escape: "Esc",
			" ": "Space",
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
			ScrollLock: "ScrollLock",
			NumLock: "NumLock",
			CapsLock: "CapsLock"
		};
		if (map[key]) {
			return map[key];
		}
		if (/^F([1-9]|1[0-9]|2[0-4])$/.test(key)) {
			return key;
		}
		return "";
	}

	function saveHotkey(value) {
		set("hotkey", value);
		let input = document.getElementById("hotkey-input");
		if (input) {
			input.value = value || t("（未设置）", "(not set)");
		}
		setText("hotkey-status", value
			? t("已保存，立即生效。", "Saved. Takes effect immediately.")
			: t("已清除全局热键。", "Global hotkey cleared."));
	}

	function updateStatus() {
		let el = document.getElementById("status-text");
		if (!el) {
			return;
		}
		let plugin = Zotero.ZoteroInTray;
		if (!plugin || !plugin.getStatus) {
			el.textContent = t("状态：插件未初始化", "Status: plugin not initialised");
			return;
		}
		let status = plugin.getStatus();
		if (status.connected) {
			el.textContent = t(
				"状态：已连接（助手 PID " + status.helperPid + "，版本 " + status.helperVersion + "）",
				"Status: connected (helper PID " + status.helperPid + ", version " + status.helperVersion + ")"
			);
		}
		else {
			el.textContent = t(
				"状态：未连接" + (status.lastError ? "（" + status.lastError + "）" : ""),
				"Status: not connected" + (status.lastError ? " (" + status.lastError + ")" : "")
			);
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
