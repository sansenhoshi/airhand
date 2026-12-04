import { useEffect, useId, useState } from "react";
import { Input, SelectField, Toggle } from "./ui";
import { useT } from "../lib/i18n";
import type { CustomQuality as Quality } from "../lib/custom-quality";

function NumberSetting({ label, value, min, max, step = 1, disabled, onChange }: {
  label: string; value: number; min: number; max: number; step?: number; disabled?: boolean; onChange: (value: number) => void;
}) {
  const id = useId();
  const [text, setText] = useState(String(value));
  useEffect(() => setText(String(value)), [value]);
  return <label className="custom-quality-field" htmlFor={id}><span>{label}</span>
    <Input id={id} type="number" inputMode="decimal" min={min} max={max} step={step} disabled={disabled}
      value={text} aria-label={label} onChange={(e) => {
        const next = e.target.value; setText(next);
        const n = Number(next);
        if (next !== "" && Number.isFinite(n) && n >= min && n <= max && (step !== 1 || Number.isInteger(n))) onChange(n);
      }} onBlur={() => {
        const n = Number(text);
        const next = text !== "" && Number.isFinite(n) ? Math.min(max, Math.max(min, n)) : value;
        const rounded = step === 1 ? Math.round(next) : Math.round(next / step) * step;
        onChange(rounded); setText(String(rounded));
      }} />
  </label>;
}

export function CustomQuality({ value, onChange, disabled }: { value: Quality; onChange: (value: Quality) => void; disabled?: boolean }) {
  const t = useT();
  return <div className="custom-quality" role="group" aria-label={t("quality.custom")}>
    <div className="custom-quality-field"><span>{t("quality.resolution")}</span>
      <SelectField label={t("quality.resolution")} value={String(value.maxShort)} disabled={disabled}
        onChange={(v) => onChange({ ...value, maxShort: Number(v) })}
        options={[720,1080,1440,2160,0].map((v) => ({ value: String(v), label: v === 0 ? t("quality.native") : v === 2160 ? "4K / 2160p" : `${v}p` }))} />
    </div>
    <div className="custom-quality-numbers">
      <NumberSetting label={t("quality.customFps")} value={value.fps} min={1} max={120} disabled={disabled} onChange={(fps) => onChange({ ...value, fps })} />
      <NumberSetting label={t("quality.customBitrate")} value={value.bitrateKbps / 1000} min={0.1} max={100} step={0.1} disabled={disabled} onChange={(mbps) => onChange({ ...value, bitrateKbps: Math.round(mbps * 1000) })} />
    </div>
    <div className="custom-quality-adaptive"><span>{t("quality.adaptive")}</span><Toggle label={t("quality.adaptive")} checked={value.adaptive} disabled={disabled} onChange={(adaptive) => onChange({ ...value, adaptive })} /></div>
    <p className="field-hint">{t("quality.customLimits")}</p>
  </div>;
}
