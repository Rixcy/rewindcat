import { mount, unmount } from "svelte";
import App from "./App.svelte";
import { command, connect, disconnect, reply, type Draft, type Event, type Options, type Replay } from "./lib/backend";
import { copies, sourceKey } from "./lib/copies.svelte";
import { editor } from "./lib/editor.svelte";
import { resetPictures } from "./lib/pictures.svelte";
import { player } from "./lib/player.svelte";
import { EMPTY, excerpt, insertVideo, newClip, placed } from "./lib/timeline";
import { view } from "./lib/view.svelte";
import "./style.css";

let app: ReturnType<typeof App> | undefined;

export async function start(target: HTMLElement, options: Options) {
  connect(options.send);
  editor.replays = options.clips;
  const draft = await command<Draft>("open", { anchor: options.anchor });
  let project = draft.project ?? EMPTY;
  if (!draft.project && draft.anchor) {
    const [source] = await editor.read([draft.anchor]);
    if (!source || !source.video) throw new Error(editor.notice ?? "Could not open the replay.");
    project = insertVideo({ ...EMPTY, media: [source] }, newClip(source), 0);
  }
  editor.open(project);
  for (const id of draft.missing) editor.missing.add(id);
  if (options.anchor && options.spoken) {
    // Edit on top of the draft, so undo brings back the whole replay or an earlier cut.
    const [source] = await editor.read([options.anchor]);
    if (!source?.video) throw new Error(editor.notice ?? "Could not open the replay.");
    const { start, end } = options.spoken;
    editor.edit(excerpt(project, source, start, end));
    editor.selected = editor.project.video.clips[0].id;
    if (draft.project?.video.clips.length) editor.notice = "Undo to go back to your earlier cut of this replay.";
  }
  // A transcript click points into the original, not into a shortened draft.
  const spot = !options.spoken && placed(project).find(({ clip }) => clip.path === options.anchor &&
    options.position >= clip.start && options.position < clip.end);
  player.time = spot ? spot.at + options.position - spot.clip.start : 0;
  if (spot) editor.selected = spot.clip.id;
  view.fit();
  app = mount(App, { target, props: { draft, options } });
}

export function updateLibrary(clips: Replay[]) {
  editor.replays = clips;
}

export function receive(message: Event) {
  switch (message.type) {
    case "editReply": reply(message); break;
    case "editBatch": app?.batch(message.runs); break;
    case "editDrop": void app?.drop(message); break;
    case "editProgress": copies.progress.set(sourceKey(message.path, message.stream), message.value); break;
  }
}

export function stop() {
  if (app) void unmount(app);
  app = undefined;
  player.pause();
  editor.open(EMPTY);
  editor.replays = [];
  player.load(editor.program);
  copies.reset();
  resetPictures();
  disconnect();
}
