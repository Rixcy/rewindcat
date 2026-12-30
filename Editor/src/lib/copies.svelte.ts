import { SvelteMap, SvelteSet } from "svelte/reactivity";
import { command } from "./backend";
import { editor } from "./editor.svelte";
import type { Media } from "./timeline";

// A separate audio element must play exactly one isolated stream. Browser
// track-selection APIs differ, so ask the host for a temporary M4A for it.
export const sourceKey = (path: string, stream: number | null) => stream == null ? path : `${path}:${stream}`;

class Copies {
  progress = new SvelteMap<string, number>();
  failed = new SvelteSet<string>();
  onready = () => {};
  #urls = new Map<string, string>();
  #converted = new Set<string>();

  url(media: Media, stream: number | null = null): string | null {
    const key = sourceKey(media.path, stream);
    if (editor.missing.has(media.path) || this.failed.has(key)) return null;
    const url = this.#urls.get(key);
    if (url) return url;
    if (!this.progress.has(key)) void this.#load(media, stream, !media.native || stream != null);
    return null;
  }

  reject(media: Media, stream: number | null) {
    const key = sourceKey(media.path, stream);
    this.#urls.delete(key);
    if (this.#converted.has(key)) {
      this.failed.add(key);
      editor.notice = `Could not play ${media.name}.`;
    } else void this.#load(media, stream, true);
  }

  async #load(media: Media, stream: number | null, convert: boolean) {
    const key = sourceKey(media.path, stream);
    this.progress.set(key, 0);
    if (convert) this.#converted.add(key);
    try {
      const url = await command<string>(convert ? "proxy" : "url", { path: media.path, stream });
      this.#urls.set(key, url);
    } catch (error) {
      this.failed.add(key);
      editor.notice = `Could not play ${media.name}: ${error}`;
    } finally {
      this.progress.delete(key);
      this.onready();
    }
  }

  reset() {
    this.progress.clear();
    this.failed.clear();
    this.#urls.clear();
    this.#converted.clear();
  }
}

export const copies = new Copies();
