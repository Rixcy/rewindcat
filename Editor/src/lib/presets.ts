import type { Preset } from "./backend";

export function preset(id: string, name: string, format: Preset["format"] = "mp4"): Preset {
  return { id, name, format, height: null, fps: null, quality: "high", maxMegabytes: null, favourite: false };
}

export const defaults: Preset[] = [
  { ...preset("discord", "Discord"), height: 1080, maxMegabytes: 10 },
  { ...preset("youtube", "YouTube"), height: 1080, fps: 60 },
  { ...preset("nitro", "Discord Nitro Basic"), height: 1080, maxMegabytes: 50 },
  preset("mp4", "Original size"),
  preset("mov", "QuickTime", "mov"),
  preset("mkv", "Matroska", "mkv"),
  preset("m4a", "Audio only", "m4a"),
];

export function summary(p: Preset) {
  const format = p.format.toUpperCase();
  if (p.format === "m4a") return `${format} · ${p.quality} quality`;
  return [format, p.height && `${p.height}p`, p.fps && `${p.fps} fps`,
    p.maxMegabytes ? `≤ ${p.maxMegabytes} MB` : `${p.quality} quality`].filter(Boolean).join(" · ");
}
