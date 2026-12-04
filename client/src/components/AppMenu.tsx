import { Button, ChoiceGroup, Input, TextArea, Toggle, Spinner } from "./ui";
// 服务器连接详情，以及设置页共用的语言、更新与帮助控件。
import { useCallback, useEffect, useId, useState, type ReactNode } from "react";
import { api, toProblem, type Problem, type ServerConfig, type UpdateChannel, type UpdateStatus } from "../lib/api";
import { focusActive } from "../lib/actions";
import { setLang, t, useLang, useT, type Lang } from "../lib/i18n";
import { problemText, serverProblemText, updateProblemText } from "../lib/messages";
import { normalizeFingerprint, validServer } from "../lib/server-config";
import { serverStatus, store, useStore } from "../lib/store";
import {
  IconCheck,
  IconChevron,
  IconCopy,
  IconKeyboard,
  IconPencil,
  IconRefresh,
  IconServer,
  IconEye,
  IconEyeOff,
  IconWarn,
} from "./Icons";
import { Popover } from "./Popover";

/** 弹出层的开关：关掉后键盘回到远程画面 */
function useMenu() {
  const [open, setOpen] = useState(false);
  const close = useCallback(() => {
    setOpen(false);
    focusActive();
  }, []);
  const toggle = useCallback(() => setOpen((o) => !o), []);
  return { open, close, toggle };
}

// ───────────────────────── 设置 ─────────────────────────

export function SettingsInfo() {
  const t = useT();
  const app = useStore((s) => s.app);
  return <div className="settings-help">
    {app?.configPath && <div className="am-stack" title={t("menu.configHint")}>
      <div className="am-row-line"><span className="am-label">{t("menu.config")}</span><CopyButton text={app.configPath} /></div>
      <div className="am-path">{breakablePath(app.configPath)}</div>
    </div>}
    {api.kind !== "web" && <details className="settings-shortcuts">
      <summary><IconKeyboard size={16} /><span>{t("menu.shortcuts")}</span><IconChevron size={15} /></summary>
      <p className="settings-hint">{t(api.independentSessions ? "workspace.shortcutsHint" : "menu.shortcutsHint")}</p>
      <div className="am-keys">
        <Keys keys={["Ctrl", "T"]}>{t("shortcut.newTab")}</Keys>
        {!api.independentSessions && <>
          <Keys keys={["Ctrl", "W"]}>{t("shortcut.closeTab")}</Keys>
          <Keys keys={["Ctrl", "Tab"]}>{t("shortcut.nextTab")}</Keys>
          <Keys keys={["Ctrl", "1~9"]}>{t("shortcut.nthTab")}</Keys>
        </>}
        <Keys keys={["Ctrl", "Shift", "T"]}>{t("shortcut.reopen")}</Keys>
      </div>
    </details>}
  </div>;
}

// ───────────────────────── 自动更新 ─────────────────────────

const CHANNELS: UpdateChannel[] = ["stable", "prerelease"];

/**
 * 自动更新（桌面版，有更新源的构建才有）：现在怎么样、一个按钮（检查 / 更新 / 重试）、更新通道、自动检查。
 * 检查、下载、安装都在 Rust 里（托盘菜单里也有同样的选项），这里只显示和转达
 */
export function UpdateGroup() {
  const t = useT();
  const u = useStore((s) => s.update);
  const updates = api.updates;
  if (!u?.enabled || !updates) return null;
  const release = "release" in u ? u.release : null;
  const pct = u.state === "downloading" && u.total > 0 ? Math.min(100, Math.floor((u.received * 100) / u.total)) : 0;
  const showRestartHint = u.canInstall && (u.state === "available" || (u.state === "failed" && release));
  return (
    <div className="am-group">
      <div className="am-row am-stack">
        <div className="am-row-line">
          <span className="am-label">{t("menu.version", { version: u.current })}</span>
          <UpdateButton u={u} />
        </div>
        <div className={`am-update ${u.state}`} role={u.state === "failed" ? "alert" : undefined}>
          <span>{updateStateText(u)}</span>
          {release?.prerelease && <span className="badge warn">{t("update.prereleaseBadge")}</span>}
          {release && (
            <Button className="am-link" onPress={() => void updates.openPage()}>
              {t("update.notes")}
            </Button>
          )}
        </div>
        {u.state === "downloading" && (
          <div className="am-progress" role="progressbar" aria-valuenow={pct} aria-valuemin={0} aria-valuemax={100}>
            <div style={{ width: `${pct}%` }} />
          </div>
        )}
        {showRestartHint && <div className="am-hint">{t("update.restartHint")}</div>}
        {!u.canInstall && release && <div className="am-hint">{t("update.manualHint")}</div>}
      </div>
      <div className="am-row am-stack">
        <div className="am-row-line">
          <span className="am-label">{t("update.channel")}</span>
          <ChoiceGroup label={t("update.channel")} value={u.channel} onChange={(channel) => void updates.setChannel(channel)}
            options={CHANNELS.map((channel) => ({ value: channel, label: t(`update.channel.${channel}` as const) }))} />
        </div>
        <div className="am-hint">{t(`update.channelHint.${u.channel}` as const)}</div>
      </div>
      <div className="am-row" title={t("update.autoHint")}>
        <span className="am-label">{t("update.auto")}</span>
        <Toggle label={t("update.auto")} checked={u.autoCheck} onChange={(value) => void updates.setAutoCheck(value)} />
      </div>
    </div>
  );
}

/** 更新现在怎么样了 */
function updateStateText(u: UpdateStatus): string {
  switch (u.state) {
    case "idle":
      return t("update.idle");
    case "checking":
      return t("update.checking");
    case "upToDate":
      return t("update.upToDate");
    case "available":
      return t("update.available", { version: u.release.version });
    case "downloading": {
      const pct = u.total > 0 ? Math.min(100, Math.floor((u.received * 100) / u.total)) : 0;
      return t("update.downloading", { version: u.release.version, pct });
    }
    case "installing":
      return t("update.installing", { version: u.release.version });
    case "failed": {
      const reason = updateProblemText(u.problem);
      return u.release
        ? t("update.failedInstall", { version: u.release.version, reason })
        : t("update.failedCheck", { reason });
    }
  }
}

/** 更新那一行右边的按钮：找到了新版本是"更新"（不能自己装时是"去下载"），没能更新是"重试"，其它时候是"检查更新" */
function UpdateButton({ u }: { u: UpdateStatus }) {
  const t = useT();
  const updates = api.updates;
  if (!updates || u.state === "downloading" || u.state === "installing") return null;
  const release = "release" in u ? u.release : null;
  const manual = !u.canInstall || (u.state === "failed" && u.problem.kind === "noPermission");
  if (release) {
    const label = manual ? t("update.download") : t(u.state === "failed" ? "update.retry" : "update.install");
    return (
      <Button className="chip-btn accent" onPress={() => void updates.install()}>
        {label}
      </Button>
    );
  }
  return (
    <Button className="chip-btn" disabled={u.state === "checking"} onPress={() => void updates.check()}>
      <IconRefresh size={13} className={u.state === "checking" ? "spin" : undefined} />
      <span>{t("update.check")}</span>
    </Button>
  );
}

/** 长路径只在分隔符后面换行，不把文件名从中间断开 */
function breakablePath(path: string): ReactNode[] {
  return path.split(/(?<=[\\/])/).map((part, i) => (
    <span key={i}>
      {part}
      <wbr />
    </span>
  ));
}

/** 复制配置文件的路径（复制不了就什么也不做，路径本身也可以选中复制） */
function CopyButton({ text }: { text: string }) {
  const t = useT();
  const [done, setDone] = useState(false);
  useEffect(() => {
    if (!done) return;
    const timer = window.setTimeout(() => setDone(false), 1500);
    return () => clearTimeout(timer);
  }, [done]);
  return (
    <Button
      className={`chip-btn ${done ? "done" : ""}`}
      onPress={() =>
        void navigator.clipboard?.writeText(text).then(
          () => setDone(true),
          () => {},
        )
      }
    >
      {done ? <IconCheck size={13} /> : <IconCopy size={13} />}
      <span>{t(done ? "menu.copied" : "menu.copy")}</span>
    </Button>
  );
}

function Keys({ keys, children }: { keys: string[]; children: ReactNode }) {
  return (
    <>
      <span className="keys">
        {keys.map((k) => (
          <kbd key={k}>{k}</kbd>
        ))}
      </span>
      <span>{children}</span>
    </>
  );
}

/** 每个选项都用它自己的语言书写，看不懂当前语言的人也能找到 */
const LANGS: { id: Lang; label: string }[] = [
  { id: "zh", label: "中文" },
  { id: "en", label: "EN" },
];

export function LangSwitch() {
  const lang = useLang();
  const choose = (l: Lang) => {
    setLang(l);
    // 同步给 Rust 端：托盘菜单、窗口标题、之后产生的提示与错误
    void api.setLanguage(l);
  };
  return <ChoiceGroup className="lang-switch" label="Language / 语言" value={lang} onChange={choose}
    options={LANGS.map((language) => ({ value: language.id, label: language.label }))} />;
}

// ───────────────────────── 服务器状态 ─────────────────────────

/** 标签栏右侧的服务器状态：一直写着是什么状态；点一下在它下面打开服务器的详情 */
export function ServerIndicator() {
  const t = useT();
  const status = useStore(serverStatus);
  const server = useStore((s) => s.server);
  const { open, close, toggle } = useMenu();
  const label = t(`server.${server.state}`);
  return (
    <div className="menu-anchor">
      <Button
        className={`server-ind ${status} ${server.state === "connecting" ? "trying" : ""} ${open ? "on" : ""}`}
        title={`${t("server.title")} · ${label}`}
        aria-expanded={open}
        onPress={toggle}
      >
        <span className="dot" />
        <span className="server-ind-text">{t(`server.short.${status}`)}</span>
      </Button>
      {open && <ServerPanel onClose={close} />}
    </div>
  );
}

function ServerPanel({ onClose }: { onClose: () => void }) {
  return <Popover className="server-panel" onClose={onClose}><ServerDetails /></Popover>;
}

export function ServerDetails() {
  const t = useT();
  const status = useStore(serverStatus);
  const server = useStore((s) => s.server);
  const problem = useStore((s) => s.serverProblem);
  const switching = useStore((s) => s.switchingServer);
  const app = useStore((s) => s.app);
  const [editing, setEditing] = useState(false);
  const [revealed, setRevealed] = useState(false);
  const addressId = useId();
  useEffect(() => setRevealed(false), [app?.server]);
  // 刚换了服务器设置、和控制端服务断开的那一下也写"正在连接"
  const state = switching && server.state === "disconnected" ? "connecting" : server.state;
  return (
    <div className="server-details">
      <div className="sp-head">
        <span className={`sp-icon ${status}`}>
          <IconServer size={18} />
        </span>
        <div className="sp-head-text">
          <div className="pop-title">{t("server.title")}</div>
          <div className={`sp-state ${status}`}>
            <span className="dot" />
            {t(`server.${state}`)}
          </div>
        </div>
      </div>

      {problem && status !== "connected" && (
        <div className="error-box left" role="alert">
          <IconWarn size={15} />
          <span>
            {serverProblemText(problem, revealed)}
            <span className="block sp-retry">{t(server.state === "connecting" ? "server.retrying" : "server.retryLater")}</span>
          </span>
        </div>
      )}

      {app && editing && api.serverSettings ? (
        <ServerForm
          onCancel={() => setEditing(false)}
          onSaved={(cfg, changed) => {
            setEditing(false);
            if (changed) store.serverSwitched();
            store.setApp({ ...app, server: cfg.server, pinned: cfg.fingerprint !== "" });
          }}
        />
      ) : (
        app && (
          <div className="sp-field">
            <div className="am-row-line">
              <span className="am-label">{t("server.address")}</span>
              <span className="sp-tools">
                {!app.pinned && (
                  <span className="badge warn" title={t("server.unpinnedHint")}>
                    {t("server.unpinned")}
                  </span>
                )}
                {api.serverSettings && (
                  <Button className="chip-btn" title={t("server.editHint")} onPress={() => setEditing(true)}>
                    <IconPencil size={12} />
                    <span>{t("server.edit")}</span>
                  </Button>
                )}
              </span>
            </div>
            <div className="sp-address-line">
              <div id={addressId} className="sp-addr mono">{revealed ? app.server : "••••••••"}</div>
              <Button className="chip-btn" aria-controls={addressId} aria-pressed={revealed}
                aria-label={t(revealed ? "server.hideAddress" : "server.showAddress")}
                onPress={() => setRevealed((value) => !value)}>
                {revealed ? <IconEyeOff size={14} /> : <IconEye size={14} />}
                {t(revealed ? "server.hide" : "server.show")}
              </Button>
            </div>
          </div>
        )
      )}

      {!editing && <p className="sp-hint">{t("server.hint")}</p>}
    </div>
  );
}

/**
 * 改服务器地址和证书指纹（桌面版）。规则和 Rust 的一样（见 server-config.ts），填得不对时就在输入框下面说明、不让保存。
 * 保存后 Rust 写进 config.toml，本机的被控端和控制台马上换过去；`changed`：设置变了（和控制端服务的连接会断开一下）
 */
function ServerForm({ onCancel, onSaved }: { onCancel: () => void; onSaved: (cfg: ServerConfig, changed: boolean) => void }) {
  const t = useT();
  const settings = api.serverSettings!;
  const [cfg, setCfg] = useState<ServerConfig | null>(null);
  const [address, setAddress] = useState("");
  const [fingerprint, setFingerprint] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<Problem | null>(null);
  const addressId = useId();
  const fpId = useId();

  useEffect(() => {
    let live = true;
    settings.get().then(
      (c) => {
        if (!live) return;
        setCfg(c);
        setAddress(c.server);
        setFingerprint(c.fingerprint);
      },
      (e) => live && setError(toProblem(e)),
    );
    return () => {
      live = false;
    };
  }, [settings]);

  if (!cfg) {
    return error ? (
      <div className="error-box left" role="alert">
        <IconWarn size={15} />
        <span>{problemText(error)}</span>
      </div>
    ) : (
      <div className="sp-loading">
        <Spinner size="sm" color="current" />
      </div>
    );
  }

  const addressOk = validServer(address);
  const fp = normalizeFingerprint(fingerprint);
  const changed = address.trim() !== cfg.server || fp !== cfg.fingerprint;
  const isDefault = address.trim() === cfg.defaultServer && fp === cfg.defaultFingerprint;
  // 没有固定指纹、还是这个服务器时，给看第一次连接时记住的证书（可以和服务器日志对一下，一键固定）
  const remembered = !fp && address.trim() === cfg.server ? cfg.remembered : null;
  const canSave = addressOk && fp !== null && changed && !busy;

  const save = async () => {
    if (!canSave || fp === null) return;
    setBusy(true);
    setError(null);
    try {
      const next = await settings.set(address.trim(), fp);
      onSaved(next, next.server !== cfg.server || next.fingerprint !== cfg.fingerprint);
    } catch (e) {
      setError(toProblem(e));
      setBusy(false);
    }
  };

  return (
    <form
      className="sp-form"
      onSubmit={(e) => {
        e.preventDefault();
        void save();
      }}
    >
      <div className="sp-field">
        <label className="am-label" htmlFor={addressId}>
          {t("server.address")}
        </label>
        <Input
          id={addressId}
          className={`sp-input mono ${address.trim() && !addressOk ? "invalid" : ""}`}
          value={address}
          placeholder={cfg.defaultServer}
          spellCheck={false}
          autoComplete="off"
          autoCapitalize="off"
          autoFocus
          disabled={busy}
          onChange={(e) => setAddress(e.target.value)}
        />
        {address.trim() && !addressOk && <div className="sp-invalid">{t("server.invalidAddress")}</div>}
      </div>

      <div className="sp-field">
        <label className="am-label" htmlFor={fpId}>
          {t("server.fingerprint")} <span className="sp-optional">{t("server.optional")}</span>
        </label>
        <TextArea
          id={fpId}
          className={`sp-input mono ${fp === null ? "invalid" : ""}`}
          rows={2}
          value={fingerprint}
          placeholder={t("server.fingerprintPlaceholder")}
          spellCheck={false}
          autoComplete="off"
          autoCapitalize="off"
          disabled={busy}
          onChange={(e) => setFingerprint(e.target.value)}
          // 指纹里没有换行：回车和地址栏一样是保存
          onKeyDown={(e) => {
            if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) {
              e.preventDefault();
              void save();
            }
          }}
        />
        {fp === null ? (
          <div className="sp-invalid">{t("server.invalidFingerprint")}</div>
        ) : (
          <div className="am-hint">{t(fp ? "server.pinnedHint" : "server.unpinnedEditHint")}</div>
        )}
        {remembered && (
          <div className="sp-remembered">
            <div className="am-row-line">
              <span>{t("server.remembered")}</span>
              <Button type="button" className="text-btn" disabled={busy} onPress={() => setFingerprint(remembered)}>
                {t("server.pinRemembered")}
              </Button>
            </div>
            <div className="mono">{remembered}</div>
          </div>
        )}
      </div>

      <div className="am-hint">{t("server.applyHint")}</div>

      {error && (
        <div className="error-box left" role="alert">
          <IconWarn size={15} />
          <span>{problemText(error)}</span>
        </div>
      )}

      <div className="sp-actions">
        {!isDefault && (
          <Button
            type="button"
            className="text-btn"
            title={t("server.useDefaultHint")}
            disabled={busy}
            onPress={() => {
              setAddress(cfg.defaultServer);
              setFingerprint(cfg.defaultFingerprint);
            }}
          >
            {t("server.useDefault")}
          </Button>
        )}
        <span className="sp-spacer" />
        <Button type="button" className="ghost-btn small" disabled={busy} onPress={onCancel}>
          {t("confirm.cancel")}
        </Button>
        <Button type="submit" className="primary-btn small" disabled={!canSave}>
          {busy && <Spinner size="sm" color="current" />}
          {t("server.save")}
        </Button>
      </div>
    </form>
  );
}
