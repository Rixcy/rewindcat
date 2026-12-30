/** Frames and waveforms for drawing clips, fetched as they come into view. */
import { SvelteMap } from "svelte/reactivity";
import * as backend from "./backend";
import type { Media } from "./timeline";

export const PEAKS_PER_SECOND = 200;
const LOADS_AT_ONCE = 4;
const LONGEST_QUEUE = 40;

let loading = 0;
let generation = 0;
const queue: (() => Promise<void>)[] = [];

/** Newest first, since older requests may have scrolled out of view. */
function enqueue(load: () => Promise<void>) {
  queue.push(load);
  if (queue.length > LONGEST_QUEUE) queue.shift();
  loadNext();
}

function loadNext() {
  const load = loading < LOADS_AT_ONCE && queue.pop();
  if (!load) return;
  const session = generation;
  loading += 1;
  void load().finally(() => {
    if (session !== generation) return;
    loading -= 1;
    loadNext();
  });
}

class Filmstrip {
  #media: Media;
  /** Loaded frames by time in milliseconds. Null marks a time with no frame. */
  #frames = new SvelteMap<number, ImageBitmap | null>();
  #loading = new Set<number>();

  constructor(media: Media) {
    this.#media = media;
  }

  /** The frame at `time`, or the closest one so far while that loads. */
  at(time: number): ImageBitmap | null {
    const last = Math.max(0, this.#media.duration - 0.1);
    const wanted = Math.round(Math.min(time, last) * 1000);
    const frame = this.#frames.get(wanted);
    if (frame) return frame;
    if (frame === undefined) enqueue(() => this.#load(wanted));

    let closest: ImageBitmap | null = null;
    let distance = Infinity;
    for (const [at, frame] of this.#frames) {
      if (frame && Math.abs(at - wanted) < distance) {
        closest = frame;
        distance = Math.abs(at - wanted);
      }
    }
    return closest;
  }

  async #load(at: number) {
    if (this.#frames.has(at) || this.#loading.has(at)) return;
    this.#loading.add(at);
    const frame = await backend
      .thumbnail(this.#media.path, at / 1000)
      .then((jpeg) => createImageBitmap(new Blob([jpeg], { type: "image/jpeg" })))
      .catch(() => null);
    this.#frames.set(at, frame);
    this.#loading.delete(at);
    if (this.#frames.size > 128) {
      const oldest = this.#frames.keys().next().value!;
      this.#frames.get(oldest)?.close();
      this.#frames.delete(oldest);
    }
  }

  clear() {
    for (const frame of this.#frames.values()) frame?.close();
    this.#frames.clear();
  }
}

const filmstrips = new Map<string, Filmstrip>();

export function filmstrip(media: Media): Filmstrip {
  let strip = filmstrips.get(media.path);
  if (!strip) filmstrips.set(media.path, (strip = new Filmstrip(media)));
  return strip;
}

const waveforms = new SvelteMap<string, Uint8Array>();
const requested = new Set<string>();

/** Loudness from 0 to 255, `PEAKS_PER_SECOND` times a second. */
export function waveform(media: Media, stream = 0): Uint8Array | undefined {
  const key = `${media.path}:${stream}`;
  if (!requested.has(key)) {
    requested.add(key);
    backend.waveform(media.path, stream).then(
      (peaks) => waveforms.set(key, peaks),
      () => requested.delete(key),
    );
  }
  return waveforms.get(key);
}

export function resetPictures() {
  generation++;
  loading = queue.length = 0;
  for (const strip of filmstrips.values()) strip.clear();
  filmstrips.clear();
  requested.clear();
  waveforms.clear();
}
