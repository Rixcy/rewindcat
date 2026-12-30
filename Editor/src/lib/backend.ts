import type { Media, Project } from "./timeline";

export interface Replay {
  id: string;
  name: string;
  date: string;
  poster?: string;
  busy: boolean;
}

export interface Options {
  anchor: string | null;
  position: number;
  /** Seconds in the anchor where the selected transcript lines are spoken. */
  spoken: { start: number; end: number } | null;
  clips: Replay[];
  mac: boolean;
  settings: { exportFormat: string; transcribe: boolean; burn: boolean; censorSwearing: boolean };
  send: (type: string, fields: object) => void;
  showClip: (id: string) => void;
}

export interface Preset {
  id: string;
  name: string;
  format: "mp4" | "mov" | "mkv" | "m4a";
  height: number | null;
  fps: number | null;
  quality: "high" | "medium" | "low";
  maxMegabytes: number | null;
  favourite: boolean;
}

export interface Run {
  id: string;
  name: string;
  progress: number | null;
  finished: boolean;
  error: string | null;
  fileName: string | null;
  clip: string | null;
  bytes: number;
  height: number;
  fps: number;
}

export interface Draft {
  anchor: string | null;
  project: Project | null;
  missing: string[];
  presets: Preset[] | null;
  destination: string;
  runs: Run[];
}

export type Event =
  | { type: "editReply"; request: string; result: unknown; error?: string }
  | { type: "editProgress"; path: string; stream: number | null; value: number }
  | { type: "editBatch"; runs: Run[] }
  | { type: "editDrop"; ids: string[]; x: number; y: number };

let send: Options["send"];
const replies = new Map<string, (reply: Extract<Event, { type: "editReply" }>) => void>();

export function connect(post: Options["send"]) {
  send = post;
}

export function command<T = void>(method: string, data: object = {}): Promise<T> {
  const request = crypto.randomUUID();
  return new Promise<T>((resolve, reject) => {
    replies.set(request, ({ result, error }) => {
      replies.delete(request);
      if (error) reject(error);
      else resolve(result as T);
    });
    // WKWebView and WebView2 need plain objects, not Svelte state proxies.
    send("editor", { request, method, ...JSON.parse(JSON.stringify(data)) });
  });
}

export function reply(message: Extract<Event, { type: "editReply" }>) {
  replies.get(message.request)?.(message);
}

export function disconnect() {
  // Ignore outstanding replies. A new editor has a new native session.
  void command("close");
  replies.clear();
}

export const openMedia = (path: string) => command<Media>("describe", { path });
export const copiedFiles = () => command<string[]>("paste");

function bytes(base64: string) {
  return Uint8Array.from(atob(base64), (byte) => byte.charCodeAt(0));
}

export const thumbnail = (path: string, time: number) => command<string>("thumb", { path, time }).then(bytes);
export const waveform = (path: string, stream: number) => command<string>("wave", { path, stream }).then(bytes);
