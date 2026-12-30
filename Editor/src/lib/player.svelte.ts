import { copies } from "./copies.svelte";
import { editor } from "./editor.svelte";
import { length, mediaFor, toFrame, type Media, type Program, type Segment } from "./timeline";

/** Lands just inside a frame, so rounding cannot show the one before it. */
const NUDGE = 0.002;
/** Sound further than this many seconds from the picture jumps back into place. */
const DRIFT = 0.1;
/** Sound closer than that, but off by more than this, speeds up or slows down until they meet. */
const LAG = 0.02;
/** Starting to play takes about this many seconds, so the next clip starts this early. */
const HEAD_START = 0.05;

/** A media element that always moves to the newest time asked for, skipping any in between. */
class Deck {
  readonly element: HTMLMediaElement;
  media = $state.raw<Media | null>(null);
  /** What is loaded, or null when there is nothing yet that will play. */
  url = $state.raw<string | null>(null);
  /** Called when the frame that was asked for is showing. */
  onsettle = () => {};
  #pending: number | null = null;
  #stream: number | null = null;

  constructor(kind: "video" | "audio") {
    this.element = document.createElement(kind);
    this.element.preload = "auto";
    this.element.setAttribute("playsinline", "");
    this.element.addEventListener("loadedmetadata", () => this.#check());
    this.element.addEventListener("loadeddata", () => this.settled && this.onsettle());
    this.element.addEventListener("seeked", () => this.#seek());
    this.element.addEventListener("error", () => this.#reject());
  }

  /** Whether the frame that was asked for is the one showing. */
  get settled() {
    const { seeking, readyState } = this.element;
    return this.#pending === null && !seeking && readyState >= HTMLMediaElement.HAVE_CURRENT_DATA;
  }

  set gain(gain: number) {
    // Web Audio silences local cross-origin URLs. Reserve 6 dB for the
    // 200% setting on every preview deck; exports use the actual gain.
    this.element.volume = gain / 2;
  }

  /** Whether this deck already has what should be played for a file. */
  holds(media: Media, stream: number | null = null) {
    return this.url !== null && this.url === copies.url(media, stream);
  }

  cue(media: Media, time: number, stream: number | null = null) {
    const url = copies.url(media, stream);
    if (url !== this.url) {
      this.close();
      this.url = url;
      if (url) this.element.src = url;
    }
    this.media = media;
    this.#stream = stream;
    this.#pending = time;
    this.#seek();
  }

  play() {
    // Pausing before playback begins rejects the promise, which is fine.
    this.element.play().catch(() => {});
  }

  close() {
    this.media = null;
    this.url = null;
    this.#pending = null;
    this.element.removeAttribute("src");
    this.element.load();
  }

  /** Some files load without an error but have no picture, or no end to seek to. */
  #check() {
    const { element } = this;
    const blank = element instanceof HTMLVideoElement && this.media?.video && !element.videoWidth;
    if (blank || !Number.isFinite(element.duration)) this.#reject();
    else this.#seek();
  }

  /** Gives up on a file that does not play here, until there is a copy that does. */
  #reject() {
    if (!this.media) return;
    copies.reject(this.media, this.#stream);
    this.cue(this.media, 0, this.#stream);
  }

  #seek() {
    const { element } = this;
    if (element.seeking || element.readyState < HTMLMediaElement.HAVE_METADATA) return;
    if (this.#pending !== null) {
      const time = this.#pending + NUDGE;
      this.#pending = null;
      if (Math.abs(element.currentTime - time) > 0.001) {
        element.currentTime = time;
        return;
      }
    }
    if (this.settled) this.onsettle();
  }
}

/**
 * Plays the timeline. Two video decks take turns, so the next clip is already waiting on its first
 * frame when the current one ends.
 */
class Player {
  time = $state(0);
  playing = $state(false);
  /** The video clip on screen. While its edge is trimmed, the playhead can be on another one. */
  clip = $state<string | null>(null);
  /** The time in that clip's file that is on screen, just inside its frame. */
  moment = $state(0);
  readonly screens = [new Deck("video"), new Deck("video")];

  /** The video element on top. */
  screen = $state.raw(this.screens[0].element as HTMLVideoElement);

  #program: Program = { video: [], audio: [], duration: 0 };
  /** The deck and segment in use now. */
  #front = $state.raw(this.screens[0]);
  #index = 0;
  /** The file that should be showing but cannot play until its copy is made. */
  waiting = $derived(this.#front.url === null ? this.#front.media : null);
  #shown: [Media, number] | null = null;
  #voices = new Map<string, Deck>();
  #lastTick = 0;

  constructor() {
    for (const deck of this.screens) {
      deck.onsettle = () => {
        if (deck !== this.#front) return;
        this.#raise();
      };
    }
    // Moves onto a copy as soon as it is ready, unless that would interrupt playback.
    copies.onready = () => {
      if (this.playing) {
        if (this.waiting) this.seek(this.time);
      } else if (this.#shown) {
        this.#show(...this.#shown);
      }
      this.#syncVoices();
    };
  }

  /** Plays an edited timeline, carrying on from the same moment. */
  load(program: Program) {
    this.#program = program;
    const kept = new Set(program.audio.map(({ id }) => id));
    for (const [id, voice] of this.#voices) {
      if (kept.has(id)) continue;
      voice.element.pause();
      voice.close();
      this.#voices.delete(id);
    }
    this.seek(this.time);
  }

  seek(time: number) {
    this.time = Math.min(Math.max(0, time), this.#program.duration);
    this.#index = this.#program.video.findLastIndex(({ at }) => at <= this.time + NUDGE);
    const segment = this.#program.video[this.#index];
    this.clip = segment?.id ?? null;
    if (!segment) {
      this.#shown = null;
      for (const deck of this.screens) deck.close();
    } else {
      const media = this.#media(segment);
      // The end of the timeline shows the last frame, not the one after it.
      const last = segment.end - 1 / (media.video?.fps ?? 60);
      const target = Math.min(segment.start + this.time - segment.at, last);
      const ahead = Math.abs(this.#front.element.currentTime - target) < DRIFT;
      if (!(this.playing && this.#front.holds(media) && this.#front.settled && ahead)) {
        this.#show(media, target);
      }
      this.#front.gain = segment.gain;
      this.#prepare();
    }
    this.#syncVoices();
  }

  /** Shows a moment of a clip's file without moving the playhead. `seek` goes back. */
  peek(media: Media, time: number, clip: string) {
    this.pause();
    this.clip = clip;
    this.#show(media, time);
  }

  play() {
    if (!this.#program.duration || this.playing) return;
    if (this.time >= this.#program.duration - 0.05) this.seek(0);
    this.playing = true;
    this.#lastTick = performance.now();
    requestAnimationFrame(this.#tick);
  }

  pause() {
    this.playing = false;
    for (const { element } of [...this.screens, ...this.#voices.values()]) element.pause();
  }

  toggle() {
    if (this.playing) this.pause();
    else this.play();
  }

  /** Moves by whole frames of the clip under the playhead. */
  step(frames: number) {
    this.pause();
    const segment = this.#program.video[this.#index];
    const media = segment && this.#media(segment);
    const fps = media?.video?.fps ?? 30;
    const position = segment ? segment.start + this.time - segment.at : this.time;
    const next = media ? toFrame(media, position + frames / fps) : position + frames / fps;
    this.seek(this.time + next - position);
  }

  #media(segment: Segment) {
    return mediaFor(editor.project, segment);
  }

  #show(media: Media, time: number) {
    this.#shown = [media, time];
    this.moment = time + NUDGE;
    // Another file loads on the other deck, so this one stays on screen until it is ready.
    if (this.#front.media?.path !== media.path) this.#swap();
    this.#front.cue(media, time);
  }

  get #back() {
    return this.screens.find((deck) => deck !== this.#front)!;
  }

  #swap() {
    this.#front.element.pause();
    this.#front = this.#back;
  }

  /** Puts the front deck on top once it has a picture to show. */
  #raise() {
    this.screen = this.#front.element as HTMLVideoElement;
    for (const deck of this.screens) {
      deck.element.style.zIndex = deck === this.#front ? "1" : "0";
    }
  }

  /** Lines the next clip up on the other deck. */
  #prepare() {
    const next = this.#program.video[this.#index + 1];
    const current = this.#program.video[this.#index];
    if (this.playing && next && this.#cutsAfter(current)) {
      this.#back.cue(this.#media(next), next.start);
    }
  }

  #tick = (now: number) => {
    if (!this.playing) return;
    const segment = this.#program.video[this.#index];
    const { element } = this.#front;
    if (!segment) {
      this.time = Math.min(this.time + (now - this.#lastTick) / 1000, this.#program.duration);
      if (this.time >= this.#program.duration) this.pause();
    } else if (this.#front.settled) {
      if (element.paused && !element.ended) {
        this.#raise();
        this.#prepare();
        this.#front.play();
      }
      this.moment = element.currentTime;
      const played = element.ended ? Infinity : element.currentTime - segment.start;
      const left = length(segment) - played;
      this.time = segment.at + Math.min(Math.max(0, played), length(segment));
      const next = this.#back;
      if (left < HEAD_START && next.settled && next.element.paused && this.#cutsAfter(segment)) {
        next.gain = 0;
        next.play();
      }
      if (left < 0.008) this.#advance(segment);
    }
    this.#lastTick = now;
    if (this.playing) {
      this.#syncVoices();
      requestAnimationFrame(this.#tick);
    }
  };

  /** Whether the picture jumps after a segment, unlike after a plain split. */
  #cutsAfter(segment: Segment) {
    const next = this.#program.video[this.#index + 1];
    return next && (next.path !== segment.path || Math.abs(next.start - segment.end) > NUDGE);
  }

  #advance(segment: Segment) {
    const next = this.#program.video[this.#index + 1];
    if (!next) {
      this.pause();
      this.time = this.#program.duration;
      return;
    }
    const cuts = this.#cutsAfter(segment);
    this.#index += 1;
    this.time = next.at;
    this.clip = next.id;
    this.moment = next.start + NUDGE;
    if (cuts) {
      this.#swap();
      const media = this.#media(next);
      const ready = Math.abs(this.#front.element.currentTime - next.start) < DRIFT;
      if (!this.#front.holds(media) || !ready) this.#front.cue(media, next.start);
      this.#raise();
    }
    this.#front.gain = next.gain;
    this.#prepare();
  }

  /** Starts, stops and lines up the audio clips around the playhead. */
  #syncVoices() {
    // Sound waits for the picture to start moving, or it would run ahead.
    const { element } = this.#front;
    const rolling = this.playing && (!this.#program.video.length || !element.paused);
    for (const segment of this.#program.audio) {
      const position = this.time - segment.at;
      let voice = this.#voices.get(segment.id);
      if (position < -1 || position >= length(segment)) {
        voice?.element.pause();
        continue;
      }
      if (!voice) this.#voices.set(segment.id, (voice = new Deck("audio")));
      voice.gain = segment.gain;

      const media = this.#media(segment);
      const target = segment.start + Math.max(0, position);
      const lag = target - voice.element.currentTime;
      if (!voice.holds(media, segment.stream) || (Math.abs(lag) > DRIFT && voice.settled)) {
        voice.cue(media, target, segment.stream);
      } else if (!rolling || position < -HEAD_START) {
        voice.element.pause();
      } else if (voice.element.paused && voice.settled) {
        voice.play();
      } else if (Math.abs(lag) > LAG) {
        // One steady rate, because changing it every frame keeps the two from ever meeting.
        voice.element.playbackRate = lag > 0 ? 1.05 : 0.95;
      } else if (Math.abs(lag) < LAG / 4) {
        voice.element.playbackRate = 1;
      }
    }
  }
}

export const player = new Player();
