import { describe, expect, test } from "vitest";
import { editor } from "./editor.svelte";
import {
  blurEverywhere,
  change,
  detach,
  EMPTY,
  excerpt,
  insertAudio,
  insertVideo,
  moveAudio,
  moveVideo,
  muteTrack,
  newClip,
  program,
  remove,
  removeBlur,
  reshape,
  setAspect,
  setBlur,
  setCrop,
  split,
  timeBlur,
  trim,
  type Media,
  type Project,
} from "./timeline";

const file = (name: string, duration: number, video = true): Media => ({
  path: name,
  name,
  duration,
  video: video ? { width: 1920, height: 1080, fps: 60, hdr: false } : null,
  audio: true,
  tracks: ["Audio"],
  burned: false,
  native: true,
});

const clip = (media: Media, id: string) => ({ ...newClip(media), id });

const game = file("game.mp4", 10);
const intro = file("intro.mp4", 4);
const music = file("music.mp3", 60, false);
const boom = file("boom.wav", 1, false);

/** `intro` then `game`, 14 seconds long. */
let project: Project = { ...EMPTY, media: [game, intro, music, boom] };
project = insertVideo(project, clip(game, "game"), 0);
project = insertVideo(project, clip(intro, "intro"), 0);

const layout = (project: Project) =>
  program(project).video.map(({ id, at, start, end }) => [id, at, start, end]);
const sounds = (project: Project) =>
  project.audio.map((track) => track.clips.map(({ id, at, start, end }) => [id, at, start, end]));

test("clips play back to back in the order they were placed", () => {
  expect(layout(project)).toEqual([
    ["intro", 0, 0, 4],
    ["game", 4, 0, 10],
  ]);
  expect(layout(moveVideo(project, "intro", 2))).toEqual([
    ["game", 0, 0, 10],
    ["intro", 10, 0, 4],
  ]);
});

describe("trimming", () => {
  test("closes the gap it leaves", () => {
    const trimmed = trim(trim(project, "intro", "start", 1), "intro", "end", 3);
    expect(layout(trimmed)).toEqual([
      ["intro", 0, 1, 3],
      ["game", 2, 0, 10],
    ]);
  });

  test("lands on a frame and stays inside the file", () => {
    const [, start] = layout(trim(project, "intro", "start", 1.01))[0].slice(1) as number[];
    expect(start).toBeCloseTo(61 / 60, 10);
    expect(layout(trim(project, "game", "end", 99))[1]).toEqual(["game", 4, 0, 10]);
    expect(layout(trim(project, "game", "start", 99))[1][2]).toBeCloseTo(9.9);
  });

  test("stops at the next sound on the track", () => {
    let mixed = insertAudio(project, clip(music, "music"), 2, 0);
    mixed = trim(mixed, "music", "end", 3);
    mixed = insertAudio(mixed, clip(boom, "boom"), 8, 0);
    expect(sounds(trim(mixed, "music", "end", 60))).toEqual([
      [
        ["music", 2, 0, 6],
        ["boom", 8, 0, 1],
      ],
    ]);
    // Its start moves with it, and cannot go back past the start of the file.
    expect(sounds(trim(mixed, "music", "start", 1))[0][0]).toEqual(["music", 3, 1, 3]);
    expect(sounds(trim(mixed, "music", "start", -5))[0][0]).toEqual(["music", 2, 0, 3]);
  });
});

describe("cutting out spoken lines", () => {
  const range = (start: number, end: number) => {
    const [, , from, to] = layout(excerpt(project, game, start, end))[0] as number[];
    return [from, to];
  };

  test("replaces the timeline with those lines and a breath either side", () => {
    const cut = excerpt(project, game, 3, 5);
    expect(cut.media).toBe(project.media);
    expect(program(cut).video).toHaveLength(1);
    expect(program(cut).video[0]).toMatchObject({ path: "game.mp4", at: 0, gain: 1 });
    expect(range(3, 5)[0]).toBeCloseTo(2.7, 10);
    expect(range(3, 5)[1]).toBeCloseTo(5.3, 10);
    expect(excerpt(EMPTY, game, 3, 5).media).toEqual([game]);
  });

  test("stays inside the recording and lands on frames", () => {
    expect(range(0.1, 9.9)).toEqual([0, 10]);
    expect(range(3.004, 5)[0] * 60).toBeCloseTo(162, 8);
    // Someone moved a line past the end of the video in a text editor.
    expect(range(20, 22)[0]).toBeCloseTo(9.9);
    expect(range(20, 22)[1]).toBe(10);
  });
});

test("splitting keeps every frame and lets each half change alone", () => {
  const halves = split(project, "game", 7, "rest");
  expect(layout(halves)).toEqual([
    ["intro", 0, 0, 4],
    ["game", 4, 0, 3],
    ["rest", 7, 3, 10],
  ]);
  expect(layout(remove(halves, "game"))).toEqual([
    ["intro", 0, 0, 4],
    ["rest", 4, 3, 10],
  ]);
  expect(split(project, "game", 4.01, "rest")).toBe(project);

  const music2 = split(insertAudio(project, clip(music, "music"), 2, 0), "music", 5, "rest");
  expect(sounds(music2)).toEqual([
    [
      ["music", 2, 0, 3],
      ["rest", 5, 3, 60],
    ],
  ]);
});

describe("sound", () => {
  test("separates Rewind Cat streams once and keeps the right stream through trims, mutes and splits", () => {
    const recording = { ...game, tracks: ["Mix", "Discord", "Microphone"] };
    const base = insertVideo({ ...EMPTY, media: [recording] }, clip(recording, "replay"), 0);
    const detached = detach(base, "replay", "chat");
    expect(detach(detached, "replay", "duplicate")).toBe(detached);
    expect(program(detached).audio.map((part) => part.stream)).toEqual([1, 2]);
    const trimmed = trim(detached, "replay", "start", 1.5);
    const splitChat = split(muteTrack(trimmed, 1), "chat", 3, "more");
    const output = program(change(splitChat, "more", { volume: 1.5 }));
    expect(output.video[0].gain).toBe(0);
    expect(output.audio.map(({ stream, start, end, gain }) => [stream, start, end, gain])).toEqual([
      [1, 1.5, 4.5, 1], [1, 4.5, 10, 1.5],
    ]);
  });

  test("detaching or trimming never makes a muted voice audible", () => {
    const detached = detach(muteTrack(project, "video"), "intro", "voice");
    expect(program(detached).audio).toEqual([]);

    // Shortening the intro makes two previously separate sounds overlap.
    let layered = insertAudio(project, clip(boom, "a"), 0.5, 0);
    layered = insertAudio(layered, clip(boom, "b"), 4, 0);
    const shorter = trim(muteTrack(layered, 0), "intro", "end", 1);
    expect(shorter.audio).toHaveLength(2);
    expect(program(shorter).audio).toEqual([]);
  });

  test("moves to a track with room instead of overlapping", () => {
    let mixed = insertAudio(project, clip(music, "music"), 0, 0);
    mixed = insertAudio(mixed, clip(boom, "boom"), 5, 0);
    expect(sounds(mixed)).toEqual([[["music", 0, 0, 60]], [["boom", 5, 0, 1]]]);

    mixed = moveAudio(trim(mixed, "music", "end", 3), "boom", 6, 0);
    expect(sounds(mixed)).toEqual([
      [
        ["music", 0, 0, 3],
        ["boom", 6, 0, 1],
      ],
    ]);
  });

  test("follows the moment of video it was placed under", () => {
    const mixed = insertAudio(project, clip(boom, "boom"), 6, 0);
    expect(sounds(trim(mixed, "intro", "end", 3))).toEqual([[["boom", 5, 0, 1]]]);
    expect(sounds(trim(mixed, "game", "start", 1))).toEqual([[["boom", 5, 0, 1]]]);
    expect(sounds(moveVideo(mixed, "game", 0))).toEqual([[["boom", 2, 0, 1]]]);
  });

  test("placed at the start stays at the start", () => {
    const mixed = insertAudio(project, clip(music, "music"), 0, 0);
    expect(sounds(trim(mixed, "intro", "start", 2))).toEqual([[["music", 0, 0, 60]]]);
  });

  test("taken from a clip stays in sync with it", () => {
    const apart = detach(project, "intro", "voice");
    expect(program(apart).video[0].gain).toBe(0);
    expect(sounds(apart)).toEqual([[["voice", 0, 0, 4]]]);
    expect(sounds(trim(apart, "intro", "start", 1))).toEqual([[["voice", 0, 1, 4]]]);
    // Later in the timeline there is room for it to start before the picture does.
    const later = moveVideo(apart, "intro", 2);
    expect(sounds(trim(later, "intro", "start", 1))).toEqual([[["voice", 9, 0, 4]]]);
  });
});

test("the program applies volume and mutes, and ends with the picture", () => {
  let mixed = insertAudio(project, clip(music, "music"), 10, 0);
  mixed = change(mixed, "intro", { volume: 0.5 });
  mixed = change(mixed, "game", { muted: true });
  expect(program(mixed)).toEqual({
    duration: 14,
    video: [
      { id: "intro", path: "intro.mp4", at: 0, start: 0, end: 4, gain: 0.5 },
      { id: "game", path: "game.mp4", at: 4, start: 0, end: 10, gain: 0 },
    ],
    audio: [{ id: "music", path: "music.mp3", at: 10, start: 0, end: 4, gain: 1 }],
  });
  expect(program(muteTrack(mixed, 0)).audio).toEqual([]);
  expect(program(muteTrack(mixed, "video")).video.map(({ gain }) => gain)).toEqual([0, 0]);
});

describe("crop", () => {
  const crops = (project: Project) => program(project).video.map(({ crop }) => crop);
  const camera = { ...file("camera.mp4", 5), video: { width: 960, height: 720, fps: 30, hdr: false } };

  test("a shape fits every clip, new clips and both halves of a split", () => {
    const wide = { x: 0.341796875, y: 0, width: 0.31640625, height: 1 };
    let vertical = setAspect({ ...project, media: [...project.media, camera] }, "9:16");
    vertical = insertVideo(split(vertical, "game", 7, "rest"), clip(camera, "camera"), 3);
    expect(crops(vertical)).toEqual([wide, wide, wide, { x: 0.2890625, y: 0, width: 0.421875, height: 1 }]);
    // Widescreen already fits the first clips, and takes the top and bottom off the last.
    expect(crops(setAspect(vertical, "16:9"))).toEqual([
      undefined, undefined, undefined, { x: 0, y: 0.125, width: 1, height: 0.75 },
    ]);
    const moved = setCrop(vertical, "game", { ...wide, x: 0 });
    expect(crops(moved).map((crop) => crop!.x)).toEqual([wide.x, 0, wide.x, 0.2890625]);
    expect(crops(setAspect(moved, "free"))).toEqual(crops(moved));
    expect(crops(setAspect(moved))).toEqual([undefined, undefined, undefined, undefined]);
  });

  test("handles stay inside the picture and keep a chosen shape", () => {
    const box = { x: 0.2, y: 0.4, width: 0.4, height: 0.2 };
    const near = (region: typeof box, [x, y, width, height]: number[]) => {
      for (const [key, value] of Object.entries({ x, y, width, height })) {
        expect(region[key as keyof typeof box]).toBeCloseTo(value, 10);
      }
    };
    near(reshape(box, [0, 0], [0.9, -0.9], 0.1), [0.6, 0, 0.4, 0.2]);
    near(reshape(box, [-1, 0], [-0.9, 0.5], 0.1), [0, 0.4, 0.6, 0.2]);
    near(reshape(box, [1, 1], [-0.9, 0.1], 0.1), [0.2, 0.4, 0.1, 0.3]);
    // Twice as wide as it is high. The top left corner holds the bottom right one still.
    near(reshape(box, [-1, -1], [-0.1, 0], 0.1, 2), [0.1, 0.35, 0.5, 0.25]);
    near(reshape(box, [1, 1], [0.9, 0.9], 0.1, 2), [0.2, 0.4, 0.8, 0.4]);
  });
});

describe("blur", () => {
  const box = { id: "box", x: 0.1, y: 0.2, width: 0.3, height: 0.4 };
  const region = { x: 0.1, y: 0.2, width: 0.3, height: 0.4 };
  const blurs = (project: Project) =>
    program(project).video.map(({ blurs }) => blurs?.map(({ start, end }) => [start, end]));

  test("stays on the same moment of a file through trims, moves and splits", () => {
    const whole = setBlur(project, "game", box);
    expect(program(whole).video[1].blurs).toEqual([{ ...region, start: 0, end: 10 }]);
    const timed = timeBlur(timeBlur(project, "game", box, "start", 4), "game", { ...box, start: 4 }, "end", 6);
    expect(blurs(timed)).toEqual([undefined, [[4, 6]]]);
    expect(blurs(moveVideo(timed, "game", 0))).toEqual([[[4, 6]], undefined]);
    expect(blurs(trim(timed, "game", "start", 5))).toEqual([undefined, [[5, 6]]]);
    expect(blurs(split(timed, "game", 9, "rest"))).toEqual([undefined, [[4, 5]], [[5, 6]]]);
    expect(blurs(split(timed, "game", 11, "rest"))).toEqual([undefined, [[4, 6]], undefined]);
  });

  test("can cover every clip, and an end before its start replaces it", () => {
    const timed = { ...box, start: 4, end: 6 };
    const everywhere = blurEverywhere(setBlur(project, "game", timed), timed);
    expect(blurs(everywhere)).toEqual([[[0, 4]], [[0, 10]]]);
    expect(blurs(removeBlur(everywhere, "intro", "box"))).toEqual([undefined, [[0, 10]]]);
    expect(blurs(timeBlur(project, "game", timed, "end", 3))).toEqual([undefined, [[0, 3]]]);
  });
});

test("detached sound leaves the crop and blur with the picture", () => {
  const edited = setBlur(setAspect(project, "9:16"), "game", { id: "box", x: 0, y: 0, width: 1, height: 1 });
  const [sound] = detach(edited, "game", "voice").audio[0].clips;
  expect(sound).not.toHaveProperty("crop");
  expect(sound).not.toHaveProperty("blurs");
});

test("crop and blur undo, redo and survive a saved draft", () => {
  editor.open(project);
  editor.edit(setAspect(editor.project, "9:16"));
  editor.edit(setBlur(editor.project, "game", { id: "box", x: 0, y: 0, width: 0.5, height: 0.5 }));
  const edited = editor.project;
  editor.undo();
  expect(editor.program.video[1]).toMatchObject({ crop: { height: 1 }, blurs: undefined });
  editor.undo();
  expect(editor.project).toBe(project);
  editor.redo();
  editor.redo();
  expect(editor.project).toBe(edited);

  editor.open(JSON.parse(JSON.stringify(edited)));
  expect(editor.program).toEqual(program(edited));
  expect(editor.project.aspect).toBe("9:16");
});
