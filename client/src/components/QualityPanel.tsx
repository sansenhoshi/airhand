import { ChoiceGroup, Toggle } from "./ui";
import { Slider } from "@heroui/react";
import { useEffect, useRef, useState } from "react";
import type { Codec, QualitySettings } from "../lib/api";
import { useT } from "../lib/i18n";
import { CODEC_PRIORITY, codecUsable } from "../lib/codec";
import { ENHANCE_LEVELS } from "../lib/enhance";
import { CODEC_LABEL, PRESETS, codecHint, matchPreset, presetDesc, presetName, presetSettings } from "../lib/presets";
import type { RemoteSession } from "../lib/session";
import { store, useSession, useStore } from "../lib/store";
import { IconInfo } from "./Icons";
import { Popover } from "./Popover";

const FPS = [15, 24, 30, 60, 90, 120];
/** 没有 label 的是"原始分辨率"（文字随界面语言） */
const RES: { v: number; label?: string }[] = [
  { v: 720, label: "720p" },
  { v: 1080, label: "1080p" },
  { v: 1440, label: "1440p" },
  { v: 2160, label: "4K" },
  { v: 0 },
];

// 码率滑块使用对数刻度：0.5 ~ 100 Mbps（与协议里 QualitySettings 的上限 100_000 kbps 一致）
const MIN_KBPS = 500;
const MAX_KBPS = 100000;
const toSlider = (kbps: number) => (Math.log(kbps / MIN_KBPS) / Math.log(MAX_KBPS / MIN_KBPS)) * 100;
const fromSlider = (v: number) => {
  const k = MIN_KBPS * Math.pow(MAX_KBPS / MIN_KBPS, v / 100);
  return k >= 10000 ? Math.round(k / 1000) * 1000 : Math.round(k / 100) * 100;
};
export const fmtKbps = (k: number) =>
  k >= 1000 ? `${(k / 1000).toFixed(k >= 10000 ? 0 : 1)} Mbps` : `${Math.round(k)} kbps`;

/**
 * 左边一列的名称。有说明的带一个 ⓘ，鼠标停在名称上显示说明：说明文字不再平铺在面板里，窗口矮时也放得下。
 * 控件分别提供可访问名称；左列保留简洁的说明标签。
 */
function Label({ text, hint }: { text: string; hint?: string }) {
  return (
    <span className="qp-label" title={hint}>
      {text}
      {hint && <IconInfo size={12} />}
    </span>
  );
}

/**
 * 画质面板：预设一行，下面是发给对方的各项设置（左名称 / 右控件，一项一行），最后是只影响本机显示的画面增强
 * （光标怎么显示在工具栏的鼠标菜单里，见 SessionView）。
 * 标题与底部的编码器信息固定，中间放不下时滚动（高度上限见 Popover 的 --pop-max-h）
 */
export function QualityPanel({ s, onClose }: { s: RemoteSession; onClose: () => void }) {
  const t = useT();
  useSession(s);
  const decoders = useStore((st) => st.decoders);
  const enhance = useStore((st) => st.enhance);
  const [draftKbps, setDraftKbps] = useState(s.settings.bitrateKbps);
  const [custom, setCustom] = useState(false);
  const timer = useRef<number | undefined>(undefined);
  const cur = s.settings;
  const preset = matchPreset(cur);
  useEffect(() => setDraftKbps(cur.bitrateKbps), [cur.bitrateKbps]);
  useEffect(() => () => window.clearTimeout(timer.current), []);
  const apply = (patch: Partial<QualitySettings>) => s.updateSettings({ ...s.settings, ...patch });
  const codecOk = (c: Codec) => codecUsable(c, decoders, s.hostCodecs);
  const activeCodec = s.encoder?.codec ?? cur.codec;
  const encoderLine = s.encoder && t("quality.encoder", {
    name: s.encoder.name,
    kind: s.encoder.hardware ? t("quality.hardware") : t("quality.software"),
    size: `${s.encoder.width}×${s.encoder.height}`,
  });
  return <Popover className="quality-panel" onClose={onClose}>
    <div className="qp-head pop-title">{t("quality.title")}</div>
    <div className="qp-body">
      <ChoiceGroup label={t("quality.preset")} value={custom ? "custom" : preset ?? "custom"}
        onChange={(value) => {
          setCustom(value === "custom");
          const selected = PRESETS.find((p) => p.id === value);
          if (selected) s.updateSettings(presetSettings(selected.id, cur.codec));
        }} options={[
          ...PRESETS.map((p) => ({ value: p.id, label: presetName(p.id), title: presetDesc(p.id) })),
          { value: "custom", label: t("quality.custom") },
        ]} />
      <div className="qp-grid">
        <Label text={t("quality.resolution")} />
        <ChoiceGroup label={t("quality.resolution")} value={String(cur.maxShort)}
          onChange={(value) => apply({ maxShort: Number(value) })}
          options={RES.map((r) => ({ value: String(r.v), label: r.label ?? t("quality.native") }))} />
        <Label text={t("quality.fps")} />
        <ChoiceGroup label={t("quality.fps")} value={String(cur.fps)} onChange={(value) => apply({ fps: Number(value) })}
          options={FPS.map((fps) => ({ value: String(fps), label: String(fps) }))} />
        <Label text={t("quality.bitrate")} hint={`0.5 ~ 100 Mbps · ${t("quality.idleHint")}`} />
        <div className="qp-bitrate">
          <Slider aria-label={t("quality.bitrate")} minValue={0} maxValue={100} step={0.5}
            value={toSlider(draftKbps)} onChange={(value) => {
              const kbps = fromSlider(Array.isArray(value) ? value[0] : value);
              setDraftKbps(kbps);
              window.clearTimeout(timer.current);
              timer.current = window.setTimeout(() => apply({ bitrateKbps: kbps }), 250);
            }}>
            <Slider.Track><Slider.Fill /><Slider.Thumb aria-valuetext={fmtKbps(draftKbps)} /></Slider.Track>
          </Slider>
          <span className="qp-value">{fmtKbps(draftKbps)}</span>
        </div>
        <Label text={t("quality.adaptive")} hint={t("quality.adaptiveHint")} />
        <Toggle label={t("quality.adaptive")} checked={cur.adaptive} onChange={(value) => apply({ adaptive: value })} />
        <Label text={t("quality.codec")} />
        <ChoiceGroup label={t("quality.codec")} value={activeCodec} onChange={(codec) => apply({ codec })}
          options={CODEC_PRIORITY.map((codec) => ({ value: codec, label: CODEC_LABEL[codec], disabled: !codecOk(codec),
            title: codecOk(codec) ? codecHint(codec) : !decoders.includes(codec) ? t("quality.noDecoder") : t("quality.noEncoder"),
          }))} />
        <div className="qp-section">{t("quality.local")}</div>
        <Label text={t("quality.enhance")} hint={t("quality.enhance.hint")} />
        <ChoiceGroup label={t("quality.enhance")} value={enhance} onChange={store.setEnhance}
          options={ENHANCE_LEVELS.map((level) => ({ value: level, label: t(`quality.enhance.${level}`) }))} />
      </div>
    </div>
    {encoderLine && <div className="qp-foot" title={encoderLine}>{encoderLine}</div>}
  </Popover>;
}
