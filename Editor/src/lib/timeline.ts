/**
 * The timeline and every way to edit it.
 *
 * Edits are plain functions that return a new project, so undo only has to keep the old one.
 * All times are in seconds.
 */

/** `path` is a Rewind Cat clip ID or native import token, never a file path. */
export interface Media {
  path: string;
  name: string;
  duration: number;
  video: { width: number; height: number; fps: number; hdr: boolean } | null;
  audio: boolean;
  tracks: string[];
  burned: boolean;
  /** Whether the webview can play the file without converting it. */
  native: boolean;
}

/** Part of a file, from `start` to `end`. */
export interface Clip {
  id: string;
  path: string;
  stream?: number;
  start: number;
  end: number;
  /** 1 leaves the sound as it is. */
  volume: number;
  muted: boolean;
}

/** Part of a picture. Every value is a share of its width or height, from 0 to 1. */
export interface Region {
  x: number;
  y: number;
  width: number;
  height: number;
}

/** A blurred box. Its times are in the file, so it stays on the same moment through trims and moves. */
export interface Blur extends Region {
  id: string;
  /** Without a time, the box lasts to that edge of the clip. */
  start?: number;
  end?: number;
}

/** The shape every video clip is cropped to. "free" leaves each crop as it was drawn. */
export type Aspect = "16:9" | "9:16" | "1:1" | "free";

/** Video clips play back to back, so their order decides when they play. */
export interface VideoClip extends Clip {
  /** Its sound was moved to an audio track. */
  detached: boolean;
  /** Without a crop, the whole picture shows. */
  crop?: Region;
  blurs?: Blur[];
}

/** Audio clips can sit anywhere, starting `at` a time on the timeline. */
export interface AudioClip extends Clip {
  at: number;
}

export interface Track<T extends Clip> {
  muted: boolean;
  clips: T[];
}

export interface Project {
  media: Media[];
  video: Track<VideoClip>;
  audio: Track<AudioClip>[];
  /** Without one, clips keep their original shape. */
  aspect?: Aspect;
}

export type Edge = "start" | "end";

/** What plays when, with mutes and volumes worked out. The player and the exporter both use it. */
export interface Program {
  video: Segment[];
  audio: Segment[];
  duration: number;
}

export interface Segment {
  id: string;
  path: string;
  stream?: number;
  start: number;
  end: number;
  at: number;
  gain: number;
  crop?: Region;
  blurs?: (Region & { start: number; end: number })[];
}

export const EMPTY: Project = { media: [], video: { muted: false, clips: [] }, audio: [] };

const SHORTEST_CLIP = 0.1;
export const MOST_BLURS = 16;
export const SMALLEST_CROP = 0.1;
export const SMALLEST_BLUR = 0.02;
export const WHOLE: Region = { x: 0, y: 0, width: 1, height: 1 };
/** Room to breathe around a spoken line. Speech timestamps are a little approximate. */
const BREATH = 0.3;

export const length = (clip: { start: number; end: number }) => clip.end - clip.start;

export function mediaFor(project: Project, clip: { path: string }): Media {
  return project.media.find((media) => media.path === clip.path)!;
}

/** Video clips with the time each one starts. */
export function placed(project: Project): { clip: VideoClip; at: number }[] {
  let at = 0;
  return project.video.clips.map((clip) => {
    const start = at;
    at += length(clip);
    return { clip, at: start };
  });
}

export function find(project: Project, id: string | null) {
  for (const { clip, at } of placed(project)) {
    if (clip.id === id) return { kind: "video" as const, clip, at };
  }
  for (const [track, { clips }] of project.audio.entries()) {
    const clip = clips.find((clip) => clip.id === id);
    if (clip) return { kind: "audio" as const, clip, at: clip.at, track };
  }
}

export function program(project: Project): Program {
  const gain = (clip: Clip, track: Track<Clip>) => (clip.muted || track.muted ? 0 : clip.volume);
  const segment = (clip: Clip, at: number, gain: number): Segment => {
    const { id, path, start, end, stream } = clip;
    return { id, path, start, end, at, gain, stream };
  };

  const video = placed(project).map(({ clip, at }) => {
    const silent = clip.detached || !mediaFor(project, clip).audio;
    const blurs = clip.blurs
      ?.map(({ x, y, width, height, ...blur }) => ({ x, y, width, height, ...blurTimes(clip, blur) }))
      .filter(({ start, end }) => end > start);
    return {
      ...segment(clip, at, silent ? 0 : gain(clip, project.video)),
      crop: clip.crop,
      blurs: blurs?.length ? blurs : undefined,
    };
  });
  const audio = project.audio.flatMap((track) =>
    track.clips.map((clip) => segment(clip, clip.at, gain(clip, track))),
  );

  const finish = ({ at, start, end }: Segment) => at + end - start;
  const duration = Math.max(0, ...(video.length ? video : audio).map(finish));
  return {
    video,
    // Sound stops with the picture, so music can be longer than the video.
    audio: audio
      .filter(({ at, gain }) => gain > 0 && at < duration)
      .map((s) => ({ ...s, end: Math.min(s.end, s.start + duration - s.at) })),
    duration,
  };
}

/** Rounds a time in a video to the start of its nearest frame. */
export function toFrame(media: Media, time: number): number {
  return media.video ? Math.round(time * media.video.fps) / media.video.fps : time;
}

export function newClip(media: Media): Clip {
  return {
    id: crypto.randomUUID(),
    path: media.path,
    start: 0,
    end: media.duration,
    volume: 1,
    muted: false,
  };
}

export function insertVideo(project: Project, clip: Clip, index: number): Project {
  const added = framed(project, { detached: false, ...clip });
  const clips = project.video.clips.toSpliced(index, 0, added);
  return follow(project, { ...project, video: { ...project.video, clips } });
}

/** Adds a sound to `track`, or to the next track with room for it. */
export function insertAudio(project: Project, clip: Clip, at: number, track: number): Project {
  return { ...project, audio: place(project.audio, { ...clip, at: Math.max(0, at) }, track) };
}

export function moveVideo(project: Project, id: string, index: number): Project {
  const from = project.video.clips.findIndex((clip) => clip.id === id);
  const clips = project.video.clips.toSpliced(from, 1);
  clips.splice(index > from ? index - 1 : index, 0, project.video.clips[from]);
  return follow(project, { ...project, video: { ...project.video, clips } });
}

export function moveAudio(project: Project, id: string, at: number, track: number): Project {
  const found = find(project, id);
  if (found?.kind !== "audio") return project;
  // Track numbers stay the same until the clip has landed, so an emptied track is dropped last.
  const audio = project.audio.map((track) => ({
    ...track,
    clips: track.clips.filter((clip) => clip.id !== id),
  }));
  return { ...project, audio: tidy(place(audio, { ...found.clip, at: Math.max(0, at) }, track)) };
}

/** The range an edge of a clip can be trimmed to. */
export function trimLimits(project: Project, id: string, edge: Edge): [number, number] {
  const found = find(project, id)!;
  const { clip } = found;
  let [first, last] = [0, mediaFor(project, clip).duration];
  if (found.kind === "audio") {
    const others = project.audio[found.track].clips.filter((other) => other.id !== id);
    const before = others.filter((other) => other.at < found.at);
    const after = others.filter((other) => other.at > found.at);
    const room = found.at - Math.max(0, ...before.map((other) => other.at + length(other)));
    first = Math.max(first, clip.start - room);
    last = Math.min(last, ...after.map((other) => clip.start + other.at - found.at));
  }
  return edge === "start"
    ? [first, Math.max(first, clip.end - SHORTEST_CLIP)]
    : [Math.min(last, clip.start + SHORTEST_CLIP), last];
}

/** Moves one edge of a clip to `time` in its file. */
export function trim(project: Project, id: string, edge: Edge, time: number): Project {
  const found = find(project, id);
  if (!found) return project;
  const [first, last] = trimLimits(project, id, edge);
  const to = Math.min(last, Math.max(first, toFrame(mediaFor(project, found.clip), time)));
  const moved = edge === "start" && found.kind === "audio" ? to - found.clip.start : 0;
  return change(project, id, { [edge]: to, ...(moved && { at: found.at + moved }) });
}

/** Starts the timeline again with just the part of a file where some lines are spoken. */
export function excerpt(project: Project, source: Media, start: number, end: number): Project {
  const media = project.media.some(({ path }) => path === source.path) ? project.media : [...project.media, source];
  const clip = newClip(source);
  const whole = insertVideo({ ...EMPTY, media }, clip, 0);
  return trim(trim(whole, clip.id, "end", end + BREATH), clip.id, "start", start - BREATH);
}

/** Cuts a clip in two at `time` on the timeline. The second half gets `newId`. */
export function split(project: Project, id: string, time: number, newId: string): Project {
  const found = find(project, id);
  if (!found) return project;
  const { clip, at } = found;
  const cut = toFrame(mediaFor(project, clip), clip.start + time - at);
  if (cut - clip.start < SHORTEST_CLIP || clip.end - cut < SHORTEST_CLIP) return project;

  const halves = <T extends Clip>(clips: T[]) =>
    clips.flatMap((other) => {
      if (other.id !== id) return other;
      const second = { ...other, id: newId, start: cut };
      if ("at" in second) Object.assign(second, { at: at + cut - clip.start });
      return [{ ...other, end: cut }, second];
    });
  return {
    ...project,
    video: { ...project.video, clips: halves(project.video.clips) },
    audio: project.audio.map((track) => ({ ...track, clips: halves(track.clips) })),
  };
}

export function remove(project: Project, id: string): Project {
  return filter(project, (clip) => clip.id !== id);
}

/** Takes a file out of the library along with every clip made from it. */
export function removeMedia(project: Project, path: string): Project {
  const media = project.media.filter((media) => media.path !== path);
  return { ...filter(project, (clip) => clip.path !== path), media };
}

/** Updates a clip in place. */
export function change(project: Project, id: string, changes: Partial<AudioClip & VideoClip>): Project {
  const apply = <T extends Clip>(clips: T[]) =>
    clips.map((clip) => (clip.id === id ? { ...clip, ...changes } : clip));
  return follow(project, {
    ...project,
    video: { ...project.video, clips: apply(project.video.clips) },
    audio: project.audio.map((track) => ({ ...track, clips: apply(track.clips) })),
  });
}

/** An isolated recording already contains every voice in its first, mixed track.
 * Use only the individual streams when detaching it, to avoid doubling the sound. */
export function detach(project: Project, id: string, newId: string): Project {
  const found = find(project, id);
  if (found?.kind !== "video" || found.clip.detached) return project;
  const { detached, crop, blurs, ...sound } = found.clip;
  const { tracks } = mediaFor(project, sound);
  if (!tracks.length) return project;
  sound.muted ||= project.video.muted;
  const first = tracks.length > 1 && tracks[0] === "Mix" ? 1 : 0;
  const clips = project.video.clips.map((clip) =>
    clip.id === id ? { ...clip, detached: true } : clip,
  );
  let next = { ...project, video: { ...project.video, clips } };
  for (let stream = first; stream < tracks.length; stream++) {
    const id = stream === first ? newId : crypto.randomUUID();
    next = insertAudio(next, { ...sound, stream, id }, found.at, 0);
  }
  return next;
}

/** The largest region of a picture with this shape, in the middle. */
function centred(media: Media, aspect: Aspect): Region | undefined {
  const ratio = shareRatio(media, aspect);
  if (!ratio || Math.abs(ratio - 1) < 0.001) return;
  const [width, height] = [Math.min(1, ratio), Math.min(1, 1 / ratio)];
  return { x: (1 - width) / 2, y: (1 - height) / 2, width, height };
}

/** How wide a region with this shape is for its height, both as shares of the picture. */
export function shareRatio({ video }: Media, aspect?: Aspect): number | undefined {
  if (!video || !aspect || aspect === "free") return;
  const [across, down] = aspect.split(":").map(Number);
  return ((across / down) * video.height) / video.width;
}

const framed = (project: Project, clip: VideoClip): VideoClip =>
  project.aspect && !clip.crop
    ? { ...clip, crop: centred(mediaFor(project, clip), project.aspect) }
    : clip;

/** Crops every video clip to a shape. "free" keeps the crops there are, and nothing removes them. */
export function setAspect(project: Project, aspect?: Aspect): Project {
  if (aspect === project.aspect) return project;
  const next = { ...project, aspect };
  if (aspect === "free") return next;
  const clips = project.video.clips.map((clip) => framed(next, { ...clip, crop: undefined }));
  return { ...next, video: { ...project.video, clips } };
}

export function setCrop(project: Project, id: string, crop: Region): Project {
  const whole = crop.width > 0.9999 && crop.height > 0.9999;
  const next = change(project, id, { crop: whole ? undefined : crop });
  return { ...next, aspect: project.aspect ?? "free" };
}

/** Moves the edges of a region that are held: -1 for left or top, 1 for right or bottom.
 * With no edge held, all of it moves. A `ratio` keeps the shape, for corners only. */
export function reshape(
  region: Region,
  [across, down]: [number, number],
  [dx, dy]: [number, number],
  smallest: number,
  ratio?: number,
): Region {
  const clamp = (n: number, low: number, high: number) => Math.min(high, Math.max(low, n));
  const { x, y, width, height } = region;
  if (!across && !down) {
    return { ...region, x: clamp(x + dx, 0, 1 - width), y: clamp(y + dy, 0, 1 - height) };
  }
  // The most it can grow before an edge meets the side of the picture.
  const widest = across < 0 ? x + width : 1 - x;
  const tallest = down < 0 ? y + height : 1 - y;
  let [w, h] = [width + across * dx, height + down * dy];
  if (ratio) {
    const most = Math.min(widest, tallest * ratio);
    w = clamp(Math.max(w, h * ratio), Math.min(most, smallest * Math.max(1, ratio)), most);
    h = w / ratio;
  } else {
    w = clamp(w, Math.min(widest, smallest), widest);
    h = clamp(h, Math.min(tallest, smallest), tallest);
  }
  return {
    x: across < 0 ? x + width - w : x,
    y: down < 0 ? y + height - h : y,
    width: w,
    height: h,
  };
}

/** When a box shows, in the file's time and within its clip. */
export function blurTimes(clip: Clip, { start, end }: { start?: number; end?: number }) {
  return { start: Math.max(clip.start, start ?? 0), end: Math.min(clip.end, end ?? Infinity) };
}

/** Adds a box to a clip, or replaces the one with its ID. */
export function setBlur(project: Project, id: string, blur: Blur): Project {
  const blurs = videoClip(project, id)?.blurs ?? [];
  const known = blurs.some((other) => other.id === blur.id);
  return change(project, id, {
    blurs: known ? blurs.map((other) => (other.id === blur.id ? blur : other)) : [...blurs, blur],
  });
}

/** Starts or ends a box at `time` in the file. The other end gives way if it is in between. */
export function timeBlur(project: Project, id: string, blur: Blur, edge: Edge, time: number): Project {
  const next = { ...blur, [edge]: time };
  if (next.start! >= next.end!) delete next[edge === "start" ? "end" : "start"];
  return setBlur(project, id, next);
}

/** Puts a box in the same place on every video clip, for as long as each one lasts. */
export function blurEverywhere(project: Project, { start, end, ...blur }: Blur): Project {
  return project.video.clips.reduce((next, clip) => setBlur(next, clip.id, blur), project);
}

export function removeBlur(project: Project, id: string, blur: string): Project {
  const blurs = videoClip(project, id)?.blurs?.filter((other) => other.id !== blur);
  return change(project, id, { blurs: blurs?.length ? blurs : undefined });
}

export const videoClip = (project: Project, id: string | null) =>
  project.video.clips.find((clip) => clip.id === id);

export function muteTrack(project: Project, track: "video" | number): Project {
  if (track === "video") {
    return { ...project, video: { ...project.video, muted: !project.video.muted } };
  }
  const audio = project.audio.map((other, index) =>
    index === track ? { ...other, muted: !other.muted } : other,
  );
  return { ...project, audio };
}

function filter(project: Project, keep: (clip: Clip) => boolean): Project {
  return follow(project, {
    ...project,
    video: { ...project.video, clips: project.video.clips.filter(keep) },
    audio: tidy(project.audio.map((track) => ({ ...track, clips: track.clips.filter(keep) }))),
  });
}

const tidy = (tracks: Track<AudioClip>[]) => tracks.filter((track) => track.clips.length);

function place(tracks: Track<AudioClip>[], clip: AudioClip, from: number, muted?: boolean): Track<AudioClip>[] {
  const isFree = (track: Track<AudioClip>) =>
    track.clips.every(
      (other) => clip.at + length(clip) <= other.at || other.at + length(other) <= clip.at,
    );
  const index = tracks.findIndex((track, i) => i >= from && (muted === undefined || track.muted === muted) && isFree(track));
  if (index < 0) return [...tracks, { muted: muted ?? false, clips: [clip] }];
  return tracks.with(index, { ...tracks[index], clips: [...tracks[index].clips, clip] });
}

/** Keeps each sound with the moment of video it started under when the clips around it move. */
function follow(before: Project, after: Project): Project {
  const from = placed(before);
  const to = new Map(placed(after).map((spot) => [spot.clip.id, spot]));

  const moved = after.audio.map((track) =>
    track.clips.map((sound) => {
      const under = from.find(({ clip, at }) => sound.at >= at && sound.at < at + length(clip));
      const now = under && to.get(under.clip.id);
      if (!now) return sound;
      const moment = under.clip.start + sound.at - under.at;
      const at = now.at + moment - now.clip.start;

      // The clip's own sound stays in sync, even past the edges of the clip.
      const inSync = sound.path === under.clip.path && Math.abs(sound.start - moment) < 0.01;
      if (inSync) return { ...sound, at: Math.max(0, at), start: sound.start + Math.max(0, -at) };
      return { ...sound, at: Math.max(now.at, at) };
    }),
  );

  // Automatically moved sounds must stay as audible (or muted) as before.
  let tracks = after.audio.map((track) => ({ ...track, clips: [] as AudioClip[] }));
  for (const [index, clips] of moved.entries()) {
    for (const clip of clips) if (length(clip) > 0) tracks = place(tracks, clip, index, after.audio[index].muted);
  }
  return { ...after, audio: tidy(tracks) };
}
