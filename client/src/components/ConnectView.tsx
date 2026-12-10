import { Button, Card, ChoiceGroup, Input, TextArea, SelectField, SettingsSection, Toggle, Spinner } from "./ui";
// 新建连接标签：输入控制码连接；下面是"我的设备"（连接过的电脑，保存在 config.toml 里），点一下就连。
//
// 输入的内容放在 store 里（Draft），切到别的标签再回来时还在。
import { useCallback, useEffect, useRef, useState, useSyncExternalStore } from "react";
import { api, toProblem, type Problem, type HostSetting, type HostSettings, type LocalHostAction, type LocalHostInfo, type PairedController, type SavedDevice } from "../lib/api";
import { closeTab, fmtCode, forgetDevice, openSession, openTerminal, renameDevice, resetDraft, showSession } from "../lib/actions";
import { deviceTitle, matchDevice, relativeTime } from "../lib/devices";
import { deviceState, deviceCanConnect } from "../lib/device-state";
import { getLang, useT } from "../lib/i18n";
import { problemText, serverProblemText, sessionStateText } from "../lib/messages";
import { THEME_MODES, setThemeMode, useThemeMode } from "../lib/theme";
import { getForceRelay, subscribeForceRelay } from "../lib/connection-policy";
import { confirmAction } from "../lib/confirmation";
import { bestCodec } from "../lib/codec";
import { CODEC_LABEL, PRESETS, presetDesc, presetName, presetSettings, qualitySummary } from "../lib/presets";
import { isDesktop, store, useSession, useSessionTitle, useStore, type Draft, type Session } from "../lib/store";

/** 这些问题要用户输入配对码（对方的身份变了也是：重新配对才认新的身份） */
const PAIRING_PROBLEMS = new Set(["pairingRequired", "pairingFailed", "pairingUnavailable", "hostKeyChanged"]);
import { IconArrowRight, IconBolt, IconCheck, IconClose, IconCopy, IconMonitor, IconSearch, IconSettings, IconTerminal, IconWarn } from "./Icons";
import { LangSwitch, ServerDetails, SettingsInfo, UpdateGroup } from "./AppMenu";
import { Logo } from "./Logo";
import { CustomQuality } from "./CustomQuality";
import { connectionShare, MAX_SHARE_BYTES, parseConnectionShare, shareText } from "../lib/connection-share";

export function ConnectView() {
  const t = useT();
  const draft = useStore((s) => s.draft);
  const server = useStore((s) => s.server);
  const serverProblem = useStore((s) => s.serverProblem);
  const decoders = useStore((s) => s.decoders);
  const customQuality = useStore((s) => s.customQuality);
  const devices = useStore((s) => s.devices);
  const statuses=useStore(s=>s.deviceStatuses);
  const updateAvailable = useStore((s) => s.update?.enabled && s.update.state === "available" ? s.update.release.version : null);
  const [selection, setSelection] = useState("connect");
  const [query, setQuery] = useState("");
  const [pairingExpanded, setPairingExpanded] = useState(false);
  const [importExpanded, setImportExpanded] = useState(false);
  const [importText, setImportText] = useState("");
  const [importFeedback, setImportFeedback] = useState<"success" | "invalid" | null>(null);
  const connectionRequest = useStore((s) => s.connectionRequest);
  const { host, setHost, refresh } = useLocalHost(false);
  const controllers = host?.pairedControllers ?? [];
  const selectedController = controllers.find((controller) => pairingSelection(controller) === selection);
  const selected = devices.find((d) => d.code === selection);
  const codeInput = useRef<HTMLInputElement | null>(null);

  // 新建连接标签总是有的时候才显示这一页；万一没有（例如状态不一致），补一个
  useEffect(() => {
    if (!draft) store.newTab();
  }, [draft]);

  const busy = draft?.busy ?? false;
  const error = draft?.error ?? null;

  // 单个原生输入框保留选择、编辑、粘贴及键盘导航的标准行为。
  useEffect(() => {
    const problem = store.get().draft?.error;
    if (selection === "connect" && !(problem && PAIRING_PROBLEMS.has(problem.kind))) codeInput.current?.focus();
  }, [selection, connectionRequest]);
  useEffect(() => setSelection("connect"), [connectionRequest]);
  useEffect(() => {
    // 要配对码时光标留在配对码里
    if (!busy && error && !PAIRING_PROBLEMS.has(error.kind)) codeInput.current?.focus();
  }, [busy, error]);

  useEffect(() => {
    if (error) setSelection("connect");
  }, [error]);

  if (!draft) return null;
  const { digits, preset, pairing } = draft;
  // 还不知道对方支持什么：先按本机能解码的选，连上后会按双方都支持的重新选（见 RemoteSession.fitCodec）
  const codec = bestCodec(decoders);
  const code = digits.join("");
  const ready = /^\d{6}$/.test(code) && code[0] !== "0";
  const online = server.state === "connected";
  const filteredDevices = devices.filter((d) => matchDevice(d, query));
  // 输入的是我的设备里的：告诉用户是哪台
  const known = ready ? devices.find((d) => d.code === code) : undefined;
  const knownOffline=!!known&&statuses[known.code]?.state==="offline";

  // 对方要配对码（或者已经粘贴 / 输入了配对码）：显示配对码一栏
  const pairingProblem = error && PAIRING_PROBLEMS.has(error.kind);
  const showPairing = pairingExpanded || pairingProblem || pairing.length > 0;
  const pairingReady = /^\d{6}$/.test(pairing);

  const setCode = (text: string, pasted = false) => {
    setImportFeedback(null);
    const only = text.replace(/\D/g, "");
    const patch: Partial<Draft> = {
      digits: Array.from({ length: 6 }, (_, i) => only[i] ?? ""), error: null,
    };
    // 一次粘贴控制码和配对码时，保留原来支持的 12 位输入。
    if (pasted && only.length === 12) patch.pairing = only.slice(6);
    store.patchDraft(patch);
  };

  const importShare = (text: string) => {
    if (store.get().draft?.busy) return false;
    try {
      const share = parseConnectionShare(text);
      store.patchDraft({ digits: share.code.split(""), pairing: share.pairing ?? "", error: null });
      setPairingExpanded(share.pairing !== null);
      setImportFeedback("success");
      setImportText("");
      setImportExpanded(false);
      codeInput.current?.focus();
      return true;
    } catch {
      setImportFeedback("invalid");
      return false;
    }
  };

  const connect = () => {
    if (!ready || busy || !online || (pairingProblem && !pairingReady)) return;
    if(known&&statuses[known.code]?.state==="offline")return;
    void openSession(code, presetSettings(preset, codec, customQuality), { pairing: pairingReady ? pairing : null });
  };

  const connectTerminal = () => {
    if (!ready || busy || !online || knownOffline || (pairingProblem && !pairingReady)) return;
    void openTerminal(code, { pairing: pairingReady ? pairing : null });
  };
  const enter = () => draft.terminal ? connectTerminal() : connect();

  /** 我的设备：用上次的画质连（没记下画质的用默认预设） */
  const openDevice = (d: SavedDevice) => {
    const current=store.get();
    const active = current.sessions.filter(isDesktop).find((s) => s.code === d.code && s.state !== "closed");
    if (active) { showSession(active); return; }
    if(!deviceCanConnect(d,current.deviceStatuses[d.code],current.server.state==="connected")||busy)return;
    void openSession(d.code, d.quality ?? presetSettings(preset, codec, customQuality));
  };

  return (
    <div className="device-workspace">
      <nav className="device-sidebar" aria-label={t("devices.title")}>
        {!api.independentSessions && <div className="workspace-brand"><Logo size={25} /><div><strong>Airhand</strong><span>{t("workspace.brandHint")}</span></div></div>}
        <Button fullWidth variant="ghost" className="device-connect-link" type="button" aria-current={selection === "connect" ? "page" : undefined} onPress={() => setSelection("connect")}>
          <IconBolt size={18} /><span className="sidebar-item-label">{t("workspace.connect")}</span>
        </Button>
        {api.kind === "desktop" && (
          <Button fullWidth variant="ghost" type="button" aria-current={selection === "local" ? "page" : undefined} onPress={() => setSelection("local")}>
            <IconMonitor size={17} /><span className="sidebar-item-label">{t("common.thisComputer")}</span>
          </Button>
        )}
        <div className="device-sidebar-scroll">
          {api.independentSessions && <SessionWindows />}
          {controllers.length > 0 && (
            <section className="device-sidebar-group">
              <h2>{t("devices.pairedControllers")}</h2>
              <ul className="device-sidebar-list" aria-label={t("devices.pairedControllers")}>
              {[...controllers].reverse().map((controller) => {
                const id = pairingSelection(controller);
                const name = controller.name.trim() || t("devices.unnamedController");
                const duplicate = controllers.some((other) => other.key !== controller.key
                  && (other.name.trim() || t("devices.unnamedController")) === name);
                return (
                  <li key={id}><Button fullWidth variant="ghost" type="button" aria-current={selection === id ? "page" : undefined}
                    title={name} onPress={() => setSelection(id)}>
                    <IconMonitor size={17} />
                    <span className="sidebar-item-label">{name}{duplicate && <small className="muted block">{controller.key.slice(0, 12)}</small>}</span>
                  </Button></li>
                );
              })}
              </ul>
            </section>
          )}
          <div className="device-sidebar-heading">
            <div className="device-sidebar-section-title"><h2>{t("devices.title")}</h2><span>{devices.length}</span></div>
            <label className="nt-search device-sidebar-search" title={t("devices.search")}>
              <IconSearch size={15} />
              <Input value={query} aria-label={t("devices.search")} placeholder={t("devices.searchPlaceholder")} onChange={(e) => setQuery(e.target.value)} />
            </label>
          </div>
          <ul className="device-sidebar-list" aria-label={t("devices.title")}>
            {filteredDevices.map((d) => (
              <li key={d.code} data-device-state={deviceState(d,statuses[d.code],online)}><Button fullWidth variant="ghost" type="button" title={deviceTitle(d)} aria-current={selection === d.code ? "page" : undefined} onPress={() => setSelection(d.code)}>
                <IconMonitor size={17} /><span className="sidebar-item-label">{deviceTitle(d)}<small className="device-presence"><i aria-hidden="true" />{t(`devices.state.${deviceState(d,statuses[d.code],online)}`)}</small></span>
              </Button></li>
            ))}
          </ul>
          {filteredDevices.length === 0 && <p className="sidebar-empty" role="status">{t(query ? "workspace.noResults" : "workspace.noDevices")}</p>}
        </div>
        <Button fullWidth variant="ghost" className="device-settings-link" type="button" aria-current={selection === "settings" ? "page" : undefined} onPress={() => setSelection("settings")}>
          <IconSettings size={17} /><span className="sidebar-item-label">{t("menu.title")}</span>
          {updateAvailable && <span className="settings-update-dot" role="img" aria-label={t("update.badge", { version: updateAvailable })} />}
        </Button>
      </nav>
      <div className="device-workspace-content">
        {selectedController ? (
          <PairedControllerDetail key={selection} controller={selectedController} onRevoked={() => {
            const id = pairingSelection(selectedController);
            setHost((current) => current && {
              ...current,
              pairedControllers: current.pairedControllers.filter((controller) => pairingSelection(controller) !== id),
            });
            refresh();
            setSelection((current) => current === id ? "local" : current);
          }} />
        ) : selection === "local" || selection.startsWith("paired:") ? <LocalDevice /> : selection === "settings" ? (
          <SettingsView />
        ) : selected ? (
          <DeviceDetail key={selected.code} device={selected} busy={busy} online={online} onConnect={() => openDevice(selected)} />
        ) : <section className="connection-home" aria-labelledby="connection-home-title">
          <header className="workspace-page-heading"><div><span className="workspace-eyebrow">{t("workspace.overview")}</span><h1 id="connection-home-title">{t("workspace.connect")}</h1><p>{t("workspace.connectHint")}</p></div></header>
          <div className={`connection-home-grid ${api.kind === "desktop" ? "has-local" : ""}`}>
          <Card className="nt-card device-detail connect-card">
          <div className="nt-head">
            <span className="section-icon"><IconBolt size={20} /></span>
            <div><h2>{t("connect.title")}</h2><p className="muted">{t("workspace.codeHint")}</p></div>
          </div>

          <div className="share-import-actions">
            <Button className="chip-btn" disabled={busy} aria-expanded={importExpanded} onPress={async () => {
              setImportFeedback(null);
              try { if (importShare(await api.localClipboardText())) return; } catch { /* Show manual input if clipboard access is unavailable. */ }
              setImportExpanded(true);
            }}>{t("share.import")}</Button>
            <Button className="text-btn" disabled={busy} onPress={() => { setImportExpanded(true); setImportFeedback(null); }}>{t("share.pasteText")}</Button>
          </div>
          {importExpanded && <div className="share-import-panel">
            <TextArea autoFocus aria-label={t("share.importText")} value={importText} maxLength={MAX_SHARE_BYTES} disabled={busy}
              placeholder={t("share.importPlaceholder")} onChange={(e) => { setImportText(e.target.value); setImportFeedback(null); }} />
            <div className="share-import-buttons"><Button className="chip-btn" disabled={busy || !importText.trim()} onPress={() => importShare(importText)}>{t("share.fill")}</Button>
              <Button className="text-btn" disabled={busy} onPress={() => setImportExpanded(false)}>{t("share.cancel")}</Button></div>
          </div>}
          {importFeedback && <p className={`share-feedback ${importFeedback === "invalid" ? "invalid" : ""}`} role={importFeedback === "invalid" ? "alert" : "status"}>{t(importFeedback === "success" ? "share.imported" : "share.invalid")}</p>}

          <div className="nt-field">
            <div className="nt-label">
              <span>
                {t("connect.code")}
                {known && <span className="nt-known">{t("devices.known", { name: deviceTitle(known) })}</span>}
              </span>
              {code.length > 0 && !busy && (
                <Button className="text-btn" onPress={() => { resetDraft(); setImportFeedback(null); codeInput.current?.focus(); }}>
                  {t("connect.clear")}
                </Button>
              )}
            </div>
            <Input ref={codeInput} id="remote-control-code" className="remote-code-input" value={code}
              placeholder="000000" inputMode="numeric" autoComplete="off" spellCheck={false} maxLength={6}
              disabled={busy} aria-label={t("connect.code")} aria-invalid={!!error}
              aria-describedby="remote-code-hint"
              onChange={(e) => setCode(e.target.value)}
              onPaste={(e) => {
                const text = e.clipboardData.getData("text");
                if (/^airhand:\/\//.test(text.trim())) { e.preventDefault(); importShare(text); return; }
                const only = text.replace(/\D/g, "");
                // 完整号码覆盖整栏；局部粘贴交给原生输入框，保留光标/选区行为。
                if (only.length >= 6) { e.preventDefault(); setCode(text, true); }
              }}
              onKeyDown={(e) => { if (e.key === "Enter") enter(); }} />
            <p id="remote-code-hint" className="field-hint">{t("workspace.inputHint")}</p>
          </div>

          {!showPairing && <Button className="text-btn pairing-expand" disabled={busy} onPress={() => setPairingExpanded(true)}>{t("workspace.addPairing")}</Button>}

          {showPairing && (
            <div className="nt-field">
              <div className="nt-label">
                <span>{t("connect.pairing")}</span>
              </div>
              <Input
                className={`pairing-input ${pairingProblem && !pairingReady ? "invalid" : ""}`}
                value={pairing}
                inputMode="numeric"
                autoComplete="off"
                maxLength={7}
                placeholder="000 000"
                disabled={busy}
                aria-label={t("connect.pairing")}
                autoFocus
                onChange={(e) => store.patchDraft({ pairing: e.target.value.replace(/\D/g, "").slice(0, 6) })}
                onKeyDown={(e) => {
                  if (e.key === "Enter") enter();
                }}
              />
              <div className="preset-desc muted small">{t("connect.pairingHint")}</div>
            </div>
          )}

          <div className="nt-field">
            <div className="nt-label">
              <span>{t("connect.quality")}</span>
            </div>
            <ChoiceGroup className="presets" label={t("connect.quality")} value={preset}
              onChange={(value) => store.patchDraft({ preset: value })} disabled={busy}
              options={[...PRESETS.map((p) => ({ value: p.id, label: presetName(p.id), title: presetDesc(p.id) })), { value: "custom", label: t("quality.custom") }]} />
            {preset === "custom" && <CustomQuality value={customQuality} onChange={store.setCustomQuality} disabled={busy} />}
            <div className="preset-desc muted small">
              {preset === "custom" ? t("quality.customSummary", { resolution: customQuality.maxShort ? `${customQuality.maxShort}p` : t("quality.native"), fps: customQuality.fps, mbps: customQuality.bitrateKbps / 1000 }) : presetDesc(preset)} · {t("connect.prefer", { codec: CODEC_LABEL[codec] })}
            </div>
            {known?.quality && (
              <div className="preset-desc muted small">{t("connect.savedDeviceQuality", { quality: qualitySummary(known.quality) })}</div>
            )}
          </div>

          {error && (
            <div className="error-box" role="alert">
              <IconWarn size={15} />
              <span>{problemText(error)}</span>
            </div>
          )}
          {knownOffline && <p className="field-hint" role="status">{t("workspace.deviceOffline")}</p>}
          {/* 连不上服务器：说明为什么连接按钮不能点（会自动重试，重试期间也留着） */}
          {!online && serverProblem && (
            <div className="error-box soft" role="status">
              <span className={`dot ${server.state === "connecting" ? "connecting" : "closed"}`} />
              <span>
                {serverProblemText(serverProblem)}
                <span className="muted small block">
                  {t(server.state === "connecting" ? "server.retrying" : "server.retryLater")}
                </span>
              </span>
            </div>
          )}

          <div className="nt-actions">
            <Button className="primary-btn" disabled={!ready || busy || !online || knownOffline || !!(pairingProblem && !pairingReady)} onPress={connect}>
              {busy && !draft.terminal ? <Spinner size="sm" color="current" /> : <IconBolt size={18} />}
              <span>{busy && !draft.terminal ? t("connect.busy") : !online ? t("connect.waitServer") : t("connect.go")}</span>
            </Button>
            <Button variant="outline" disabled={!ready || busy || !online || knownOffline || !!(pairingProblem && !pairingReady)} title={t("connect.terminalTip")} onPress={connectTerminal}>
              {busy && draft.terminal ? <Spinner size="sm" color="current" /> : <IconTerminal size={18} />}
              <span>{t("connect.terminal")}</span>
            </Button>
          </div>
        </Card>
        {api.kind === "desktop" && <LocalDevice compact />}
        </div>
        <p className="connection-home-note"><IconMonitor size={16} />{t("workspace.savedHint")}</p>
        </section>}
      </div>
    </div>
  );
}

function SettingsView() {
  const t = useT();
  const app = useStore((s) => s.app);
  const decoders = useStore((s) => s.decoders);
  const preset = useStore((s) => s.draft?.preset ?? "balanced");
  const customQuality = useStore((s) => s.customQuality);
  const updatesEnabled = useStore((s) => s.update?.enabled);
  const theme = useThemeMode();
  const forceRelay = useSyncExternalStore(subscribeForceRelay, getForceRelay);
  const [networkBusy, setNetworkBusy] = useState(!!api.connectionPolicy);
  const [networkError, setNetworkError] = useState<Problem | null>(null);
  useEffect(() => {
    let live = true;
    void api.connectionPolicy?.get().catch((e) => { if (live) setNetworkError(toProblem(e)); })
      .finally(() => { if (live) setNetworkBusy(false); });
    return () => { live = false; };
  }, []);
  const changeNetworkPolicy = async (on: boolean) => {
    setNetworkBusy(true);
    setNetworkError(null);
    try { await api.connectionPolicy?.set(on); }
    catch (e) { setNetworkError(toProblem(e)); }
    finally { setNetworkBusy(false); }
  };
  return <section className="settings-page" aria-labelledby="settings-title">
    <header className="device-settings-heading">
      <div><h1 id="settings-title">{t("menu.title")}</h1><p className="settings-hint">{t("settings.description")}</p></div>
      <SettingsVersion />
    </header>
    <div className="settings-grid">
      <SettingsSection title={t("settings.appearance")} description={t("settings.appearanceHint")}>
        <div className="settings-row"><span>{t("settings.theme")}</span>
          <ChoiceGroup label={t("settings.theme")} value={theme} onChange={setThemeMode}
            options={THEME_MODES.map((mode) => ({ value: mode, label: t(`settings.theme.${mode}`) }))} />
        </div>
        <div className="settings-row"><span>{t("menu.language")}</span><LangSwitch /></div>
        <div className="settings-row"><span>{t("menu.name")}</span><strong>{app?.hostname || t("common.thisComputer")}</strong></div>
      </SettingsSection>
      {api.hostSettings && <SettingsSection title={t("settings.host")} description={t("settings.hostHint")}>
        <HostSettingsControls settings={api.hostSettings} />
      </SettingsSection>}
      {api.kind === "desktop" && <SettingsSection title={t("settings.codes")} description={t("settings.codesHint")} wide>
        <LocalDeviceSettings />
      </SettingsSection>}
      <SettingsSection title={t("settings.connection")} description={t("settings.connectionHint")}>
        <div className="settings-row"><span>{t("connect.quality")}</span>
          <SelectField label={t("connect.quality")} value={preset} onChange={store.setDefaultPreset}
            options={[...PRESETS.map((p) => ({ value: p.id, label: presetName(p.id) })), { value: "custom", label: t("quality.custom") }]} />
        </div>
        {preset === "custom" && <CustomQuality value={customQuality} onChange={store.setCustomQuality} />}
        <p className="settings-hint">{presetDesc(preset)}</p>
        <div className="settings-row"><span>{t("quality.codec")}</span><span>{decoders.map((codec) => CODEC_LABEL[codec]).join(" / ")}</span></div>
      </SettingsSection>
      <SettingsSection title={t("settings.network")}>
        <ServerDetails />
        {api.connectionPolicy && <>
          <div className="settings-row"><span>{t("settings.forceRelay")}</span>
            <Toggle label={t("settings.forceRelay")} checked={forceRelay} disabled={networkBusy}
              onChange={(on) => void changeNetworkPolicy(on)} />
          </div>
          <p className="settings-hint">{t("settings.forceRelayHint")}</p>
          {networkError && <div className="error-box left" role="alert">{problemText(networkError)}</div>}
        </>}
      </SettingsSection>
      {updatesEnabled && api.updates && <SettingsSection title={t("update.title")}><UpdateGroup /></SettingsSection>}
      {api.kind === "desktop" && <SettingsSection title={t("settings.help")}><SettingsInfo /></SettingsSection>}
    </div>
  </section>;
}

function SessionWindows() {
  const t = useT();
  const sessions = useStore((s) => s.sessions);
  const subscribe = useCallback((notify: () => void) => {
    const stops = sessions.map((s) => s.subscribe(notify));
    return () => stops.forEach((stop) => stop());
  }, [sessions]);
  useSyncExternalStore(subscribe, () => sessions.map((s) => s.getVersion()).join(","));
  const active = sessions.filter((s) => s.state !== "closed");
  if (!active.length) return null;
  return <section className="session-windows"><h2>{t("workspace.sessionWindows")}</h2>
    <ul className="device-sidebar-list" aria-label={t("workspace.sessionWindows")}>{active.map((session) => <SessionWindow key={session.id} session={session} />)}</ul>
  </section>;
}

function SessionWindow({ session }: { session: Session }) {
  const t = useT();
  const name = useSessionTitle(session);
  return <li className="session-window-row">
    <Button variant="ghost" onPress={() => isDesktop(session) ? showSession(session) : store.setView(session.id)} title={t("workspace.openWindow", { name })}>
      {isDesktop(session) ? <IconMonitor size={17} /> : <IconTerminal size={17} />}<span className="sidebar-item-label">{name}<small className="block muted">{sessionStateText(session)}</small></span>
    </Button>
    <Button className="icon-btn session-window-disconnect" title={t("workspace.disconnectWindow", { name })} onPress={() => closeTab(session.id)}><IconClose size={13} /></Button>
  </li>;
}

function SettingsVersion() {
  const version = useStore((s) => s.app?.version);
  return version ? <span className="muted small">Airhand v{version}</span> : null;
}

function HostSettingsControls({ settings }: { settings: NonNullable<typeof api.hostSettings> }) {
  const t = useT();
  const [current, setCurrent] = useState<HostSettings | null>(null);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState<HostSetting | null>(null);
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    let active = true;
    let receivedUpdate = false;
    const stop = settings.onChanged((value) => {
      if (!active) return;
      receivedUpdate = true;
      setCurrent(value);
      setLoading(false);
    });
    void settings.get().then((value) => {
      if (active && !receivedUpdate) setCurrent(value);
    }).catch(() => {
      if (active && !receivedUpdate) setCurrent(null);
    }).finally(() => {
      if (active) setLoading(false);
    });
    return () => {
      active = false;
      stop();
    };
  }, [settings]);

  const save = async (setting: HostSetting, value: boolean) => {
    setSaving(setting);
    setFailed(false);
    try {
      const saved = await settings.set(setting, value);
      setCurrent((prev) => prev && { ...prev, [setting]: saved });
    } catch {
      setFailed(true);
    } finally {
      setSaving(null);
    }
  };

  return (
    <div className="device-setting-controls">
      <div className="device-setting-toggle">
        <span>{t("menu.lockOnEnd")}</span>
        <Toggle label={t("menu.lockOnEnd")} checked={current?.lockOnEnd === true}
          disabled={current?.lockOnEnd == null || saving !== null} onChange={(value) => void save("lockOnEnd", value)} />
      </div>
      {current?.autostart != null && <div className="device-setting-toggle">
        <span>{t(current.autostartAtSignIn ? "menu.autostartAtSignIn" : "menu.autostart")}</span>
        <Toggle label={t(current.autostartAtSignIn ? "menu.autostartAtSignIn" : "menu.autostart")}
          checked={current.autostart} disabled={saving !== null} onChange={(value) => void save("autostart", value)} />
      </div>}
      {!loading && current?.lockOnEnd == null && <p className="muted small" role="status">{t("menu.hostUnavailable")}</p>}
      {failed && <p role="alert">{t("menu.saveHostSettingFailed")}</p>}
    </div>
  );
}

function useLocalHost(revealed: boolean) {
  const [host, setHost] = useState<LocalHostInfo | null>(null);
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    if (!api.localHostInfo) return;
    let active = true;
    let timer: number | undefined;
    const refresh = async () => {
      try {
        const info = await api.localHostInfo?.(revealed);
        if (active) setHost(info ?? null);
      } catch {
        if (active) setHost(null);
      }
      if (active) timer = window.setTimeout(refresh, 1000);
    };
    void refresh();
    return () => {
      active = false;
      window.clearTimeout(timer);
    };
  }, [revealed, revision]);
  return { host, setHost, refresh: () => setRevision((current) => current + 1) };
}

function pairingSelection(controller: PairedController) {
  return `paired:${controller.key}:${controller.since}`;
}

function PairedControllerDetail({ controller, onRevoked }: { controller: PairedController; onRevoked: () => void }) {
  const t = useT();
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const name = controller.name.trim() || t("devices.unnamedController");
  const identity = controller.key.slice(0, 12);
  const pairedAt = new Date(controller.since);
  const revoke = async () => {
    if (!api.revokePairing || busy || !(await confirmAction({ title: t("devices.revokePairing"), description: t("devices.confirmRevokePairing", { name, identity }), confirmLabel: t("devices.revokePairing") }))) return;
    setBusy(true);
    setFailed(false);
    try {
      await api.revokePairing(controller.key, controller.since);
      onRevoked();
    } catch {
      setFailed(true);
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card className="nt-card device-detail">
      <h1>{name}</h1>
      <p className="muted">{t("devices.controllerIdentity", { identity })}</p>
      {controller.since > 0 && Number.isFinite(pairedAt.getTime()) && (
        <p className="muted">{t("devices.pairedAt", { date: pairedAt.toLocaleString(getLang() === "zh" ? "zh-CN" : "en") })}</p>
      )}
      <Button type="button" className="danger-btn" disabled={busy} onPress={() => void revoke()}>{t("devices.revokePairing")}</Button>
      {failed && <p role="alert">{t("devices.revokePairingFailed")}</p>}
    </Card>
  );
}

function LocalDeviceSettings() {
  const t = useT();
  const [revealed, setRevealed] = useState(false);
  const [pending, setPending] = useState<LocalHostAction | null>(null);
  const [message, setMessage] = useState<"copied" | "saved" | "failed" | null>(null);
  const { host, setHost } = useLocalHost(revealed);

  const act = async (action: LocalHostAction) => {
    if (pending || !api.localHostAction) return;
    if (action === "newCode" && !(await confirmAction({ title: t("menu.newCode"), description: t("menu.confirmNewCode"), confirmLabel: t("menu.newCode") }))) return;
    setPending(action);
    setMessage(null);
    try {
      await api.localHostAction(action);
      setMessage(action === "copyCode" || action === "copyPairing" ? "copied" : "saved");
    } catch {
      setMessage("failed");
    } finally {
      setPending(null);
    }
  };

  return (
    <div className="device-host-settings">
      <p>{t("server.title")} · {host?.server ? t(`server.${host.server.state}`) : "—"}</p>
      <div className="device-codes">
        <div>
          <span>{t("connect.code")}</span>
          <output>{host?.code ? fmtCode(String(host.code)) : "—"}</output>
          <div className="device-settings-actions">
            <Button type="button" className="chip-btn" disabled={!host?.code || pending !== null} onPress={() => void act("copyCode")}>{t("menu.copyCode")}</Button>
            <Button type="button" className="chip-btn" disabled={!host?.code || pending !== null} onPress={() => void act("newCode")}>{t("menu.newCode")}</Button>
          </div>
        </div>
        <div>
          <span>{t("connect.pairing")}</span>
          <output>{host?.pairingAvailable ? revealed ? host.pairing ?? "—" : "••• •••" : "—"}</output>
          <div className="device-settings-actions">
            <Button type="button" className="chip-btn" aria-pressed={revealed} disabled={!host?.pairingAvailable} onPress={() => {
              if (revealed && host) setHost({ ...host, pairing: null });
              setRevealed(!revealed);
            }}>{t(revealed ? "devices.hidePairing" : "devices.showPairing")}</Button>
            <Button type="button" className="chip-btn" disabled={!host?.pairingAvailable || pending !== null} onPress={() => void act("copyPairing")}>{t("menu.copyPairing")}</Button>
            <Button type="button" className="chip-btn" disabled={!host?.pairingAvailable || pending !== null} onPress={() => void act("newPairing")}>{t("menu.newPairing")}</Button>
          </div>
        </div>
      </div>
      {host?.pairingLocked && <p role="status">{t("devices.pairingPaused")}</p>}
      {message && <p role={message === "failed" ? "alert" : "status"}>{t(message === "copied" ? "menu.copied" : message === "saved" ? "menu.hostActionSaved" : "menu.hostActionFailed")}</p>}
    </div>
  );
}

function LocalDevice({ compact = false }: { compact?: boolean }) {
  const t = useT();
  const name = useStore((s) => s.app?.hostname);
  const [revealed, setRevealed] = useState(false);
  const [pending, setPending] = useState<"copyCode" | "copyPairing" | null>(null);
  const [copied, setCopied] = useState<"copyCode" | "copyPairing" | null>(null);
  const [failed, setFailed] = useState(false);
  const [exporting, setExporting] = useState(false);
  const [exportFeedback, setExportFeedback] = useState<"copied" | "failed" | null>(null);
  const copiedTimer = useRef<number | undefined>(undefined);
  const { host, setHost } = useLocalHost(revealed);
  const exportShare = async () => {
    if (exporting || !api.localHostInfo) return;
    setExporting(true); setExportFeedback(null);
    try {
      // Fetch current codes only on export, including pairing even if it is hidden.
      const current = await api.localHostInfo(true);
      if (!current.code || (current.pairingAvailable && !current.pairing)) throw new Error("hostUnavailable");
      const share = connectionShare(String(current.code), current.pairingAvailable ? current.pairing : null);
      await navigator.clipboard.writeText(shareText(share));
      setExportFeedback("copied");
    } catch { setExportFeedback("failed"); }
    finally { setExporting(false); }
  };
  useEffect(() => () => window.clearTimeout(copiedTimer.current), []);
  const copy = async (action: "copyCode" | "copyPairing") => {
    if (pending || !api.localHostAction) return;
    window.clearTimeout(copiedTimer.current);
    setPending(action);
    setCopied(null);
    setFailed(false);
    try {
      await api.localHostAction(action);
      setCopied(action);
      copiedTimer.current = window.setTimeout(() => setCopied(null), 2000);
    } catch {
      setFailed(true);
    } finally {
      setPending(null);
    }
  };
  const copyLabel = (action: "copyCode" | "copyPairing") => <>
    {pending === action ? <Spinner size="sm" color="current" /> : copied === action ? <IconCheck size={14} /> : <IconCopy size={14} />}
    {t(copied === action ? "menu.copied" : action === "copyCode" ? "menu.copyCode" : "menu.copyPairing")}
  </>;
  return (
    <Card className={`nt-card device-detail local-device ${compact ? "local-device-compact" : ""}`}>
      <div className="local-device-heading"><span className="section-icon"><IconMonitor size={20} /></span><div>
        {compact ? <h2>{t("workspace.allowAccess")}</h2> : <h1>{name || t("common.thisComputer")}</h1>}
        <p className="muted">{compact ? name || t("common.thisComputer") : t("workspace.allowHint")}</p>
      </div></div>
      <div className="device-codes device-code-cards">
        <div>
          <span>{t("connect.code")}</span>
          <output>{host?.code ? fmtCode(String(host.code)) : "—"}</output>
          <div className="device-code-actions">
            <Button type="button" className="chip-btn" disabled={!api.localHostAction || !host?.code || pending !== null} onPress={() => void copy("copyCode")}>{copyLabel("copyCode")}</Button>
          </div>
        </div>
        <div>
          <span>{t("connect.pairing")}</span>
          <output>{host?.pairingAvailable ? revealed ? host.pairing ? fmtCode(host.pairing) : "—" : "••• •••" : "—"}</output>
          <div className="device-code-actions">
            <Button type="button" className="chip-btn" disabled={!api.localHostAction || !host?.pairingAvailable || pending !== null} onPress={() => void copy("copyPairing")}>{copyLabel("copyPairing")}</Button>
            {host?.pairingAvailable && <Button type="button" className="text-btn" aria-pressed={revealed} onPress={() => {
              if (revealed) setHost({ ...host, pairing: null });
              setRevealed(!revealed);
            }}>{t(revealed ? "devices.hidePairing" : "devices.showPairing")}</Button>}
          </div>
        </div>
      </div>
      <div className="share-export-actions"><Button className="chip-btn" disabled={!host?.code || exporting || pending !== null} onPress={() => void exportShare()}><IconCopy size={14} />{t("share.copy")}</Button></div>
      {exportFeedback && <p className="share-feedback" role={exportFeedback === "failed" ? "alert" : "status"}>{t(`share.${exportFeedback}`)}</p>}
      <p className="field-hint local-device-note">{t("workspace.shareHint")}</p>
      {copied && <p role="status">{t("menu.copied")}</p>}
      {failed && <p role="alert">{t("menu.hostActionFailed")}</p>}
      {host?.pairingLocked && <p role="status">{t("devices.pairingPaused")}</p>}
      {!!host?.controllers && <p role="status">{t("devices.incoming", { n: host.controllers })}</p>}
    </Card>
  );
}

function DeviceDetail({ device, busy, online, onConnect }: {
  device: SavedDevice; busy: boolean; online: boolean; onConnect: () => void;
}) {
  const t = useT();
  const status=useStore(s=>s.deviceStatuses[device.code]);
  const preview=useStore(s=>s.devicePreviews[device.code]);
  const state=deviceState(device,status,online);
  const canPreview=state==="online"&&!!status?.preview;
  useEffect(()=>{
    if(!canPreview || preview !== undefined)return;
    void api.requestDevicePreview(Number(device.code)).catch(()=>store.setDevicePreview(Number(device.code),null));
  },[device.code,canPreview,preview]);
  const sessions = useStore((s) => s.sessions);
  const session = sessions.filter(isDesktop).find((s) => s.code === device.code);
  useSession(session);
  const hasWindow = api.independentSessions && session && session.state !== "closed";
  const canConnect = !busy && deviceCanConnect(device,status,online);
  const [alias, setAlias] = useState<string | null>(null);
  const nameInput = useRef<HTMLInputElement | null>(null);
  const editingName = alias !== null;
  useEffect(() => {
    if (editingName) { nameInput.current?.focus(); nameInput.current?.select(); }
  }, [editingName]);

  const lastUsed = relativeTime(device.lastUsed, Date.now(), getLang() === "zh" ? "zh-CN" : "en");
  return (
    <Card className="nt-card device-detail device-overview">
      <h1>{deviceTitle(device)}</h1>
      <p className="muted">{[device.alias && device.name, device.os, fmtCode(device.code), lastUsed].filter(Boolean).join(" · ")}</p>
      <p className="device-detail-presence" data-device-state={state} role="status"><span className="device-presence"><i aria-hidden="true" />{t(`devices.state.${state}`)}</span>
        <span className="muted">{t("devices.lastSeen",{time:state==="online"?t("devices.now"):status?.lastSeenMs?new Date(status.lastSeenMs).toLocaleString(getLang()==="zh"?"zh-CN":"en"):t("devices.noLastSeen")})}</span>
        {session && <span className="muted">{sessionStateText(session)}</span>}
      </p>
      {device.quality && <p className="muted small">{t("devices.quality", { quality: qualitySummary(device.quality) })}</p>}
      <Button type="button" variant="ghost" className="device-preview" disabled={!canConnect} onPress={onConnect} aria-label={t(hasWindow ? "workspace.openWindow" : "devices.previewConnect",{name:deviceTitle(device)})}>
        {preview&&state==="online"?<img src={preview.url} width="320" height="180" alt={t("devices.previewAlt",{name:deviceTitle(device)})} />:
          <span className="device-preview-placeholder"><IconMonitor size={44}/><span>{state==="online"?t(canPreview&&preview===undefined?"devices.previewLoading":"devices.previewUnavailable"):t(`devices.state.${state}`)}</span></span>}
        {canConnect && <span className="device-preview-entry" aria-hidden="true"><span>
          {t("devices.enterDesktop")}<IconArrowRight size={18} />
        </span></span>}
      </Button>
      <Button type="button" variant="outline" disabled={!canConnect} title={t("connect.terminalTip")} onPress={() => void openTerminal(device.code)}><IconTerminal size={16} />{t("connect.terminal")}</Button>
      {state==="unknown"&&<p className="muted device-state-hint">{t("devices.unknownHint")}</p>}
      {state==="unpaired"&&<Button type="button" className="text-btn" onPress={()=>{store.patchDraft({digits:device.code.split(""),pairing:"",error:{kind:"pairingRequired"}});store.setView("new");}}>{t("devices.repair")}</Button>}
      <div className="device-management-actions">
        <form className="device-name-form" data-editing={editingName || undefined} onSubmit={(e) => {
          e.preventDefault();
          if (alias === null) return;
          renameDevice(device.code, alias);
          setAlias(null);
        }}>
          <Input ref={nameInput} aria-label={t("devices.nameLabel")} maxLength={60}
            value={alias ?? deviceTitle(device)} readOnly={!editingName} disabled={!editingName}
            placeholder={device.name || fmtCode(device.code)}
            onChange={(e) => { if (editingName) setAlias(e.target.value); }}
            onKeyDown={(e) => {
              if (editingName && e.key === "Escape") { e.preventDefault(); setAlias(null); }
            }} />
          {editingName ? <>
            <Button type="submit" variant="primary">{t("devices.saveAlias")}</Button>
            <Button type="button" variant="outline" onPress={() => setAlias(null)}>{t("confirm.cancel")}</Button>
          </> : <Button type="button" variant="outline" onPress={() => setAlias(deviceTitle(device))}>{t("devices.rename")}</Button>}
        </form>
      <Button type="button" className="device-remove-button" variant="danger-soft" onPress={async () => {
        if (await confirmAction({ title: t("devices.forget"), description: t("devices.confirmRemove", { name: deviceTitle(device) }), confirmLabel: t("devices.forget") })) forgetDevice(device.code);
      }}>{t("devices.forget")}</Button>
      </div>
    </Card>
  );
}
