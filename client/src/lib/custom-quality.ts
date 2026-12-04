import type { QualitySettings } from "./api";

export type CustomQuality = Omit<QualitySettings, "codec">;
export const DEFAULT_CUSTOM_QUALITY: CustomQuality = { fps: 60, bitrateKbps: 8000, maxShort: 1080, adaptive: true };

/** Same frame/bitrate limits as the wire protocol, also used for persisted data. */
export function normalizeCustomQuality(value: unknown): CustomQuality {
  const s = value && typeof value === "object" ? value as Record<string, unknown> : {};
  const number = (key: keyof CustomQuality, min: number, max: number) => {
    const v = s[key];
    return typeof v === "number" && Number.isFinite(v)
      ? Math.min(max, Math.max(min, Math.round(v))) : DEFAULT_CUSTOM_QUALITY[key] as number;
  };
  return {
    fps: number("fps", 1, 120), bitrateKbps: number("bitrateKbps", 100, 100000), maxShort: number("maxShort", 0, 65535),
    adaptive: typeof s.adaptive === "boolean" ? s.adaptive : DEFAULT_CUSTOM_QUALITY.adaptive,
  };
}
