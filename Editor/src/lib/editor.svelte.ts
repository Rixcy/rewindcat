import { SvelteSet } from "svelte/reactivity";
import { openMedia, type Replay } from "./backend";
import { EMPTY, find, MOST_BLURS, program, type Media, type Project } from "./timeline";

const UNDO_STEPS = 100;

/** The open project, its history and the selected clip. */
class Editor {
  project = $state.raw<Project>(EMPTY);
  replays = $state.raw<Replay[]>([]);
  #selected = $state<string | null>(null);
  /** What the preview is being used to edit. */
  tool = $state<"crop" | "blur" | null>(null);
  /** The selected blur box. Delete removes it instead of the clip. */
  blur = $state<string | null>(null);
  /** Library files that have been moved or deleted. */
  missing = new SvelteSet<string>();
  /** A short message for the user, such as why a file did not open. */
  notice = $state<string | null>(null);

  #past = $state.raw<Project[]>([]);
  #future = $state.raw<Project[]>([]);
  #gesture: string | null = null;

  program = $derived(program(this.project));
  selection = $derived(find(this.project, this.selected));
  canUndo = $derived(this.#past.length > 0);
  canRedo = $derived(this.#future.length > 0);

  get selected() {
    return this.#selected;
  }

  set selected(id: string | null) {
    this.#selected = id;
    this.blur = null;
  }

  /** Opens a saved project. */
  open(project: Project) {
    this.#past = [];
    this.#future = [];
    this.#gesture = null;
    this.missing.clear();
    this.notice = null;
    this.selected = project.video.clips[0]?.id ?? null;
    this.tool = null;
    this.project = project;
  }

  /** Applies an edit. Edits that share a `gesture`, such as one slider drag, undo together. */
  edit(next: Project, gesture: string | null = null) {
    if (next === this.project) return;
    if (next.video.clips.length + next.audio.reduce((n, track) => n + track.clips.length, 0) > 64) {
      this.notice = "A cut can have up to 64 video and audio clips.";
      this.selected = null;
      return;
    }
    if (next.video.clips.some(({ blurs }) => blurs && blurs.length > MOST_BLURS)) {
      this.notice = `A clip can have up to ${MOST_BLURS} blur boxes.`;
      return;
    }
    if (!gesture || gesture !== this.#gesture) {
      this.#past = [...this.#past, this.project].slice(-UNDO_STEPS);
    }
    this.#gesture = gesture;
    this.#future = [];
    this.project = next;
  }

  endGesture() {
    this.#gesture = null;
  }

  undo() {
    const project = this.#past.at(-1);
    if (!project) return;
    this.#past = this.#past.slice(0, -1);
    this.#future = [...this.#future, this.project];
    this.#restore(project);
  }

  redo() {
    const project = this.#future.at(-1);
    if (!project) return;
    this.#future = this.#future.slice(0, -1);
    this.#past = [...this.#past, this.project];
    this.#restore(project);
  }

  #restore(project: Project) {
    this.#gesture = null;
    this.project = project;
  }

  /** Reads files that are not in the library yet and returns the media for every path that opened. */
  async read(paths: string[]): Promise<Media[]> {
    const read = await Promise.allSettled(
      paths.map((path) => {
        const known = this.project.media.find((media) => media.path === path);
        return known && !this.missing.has(path) ? known : openMedia(path);
      }),
    );
    const failed = read.find((result) => result.status === "rejected");
    if (failed) this.notice = `Could not open media: ${failed.reason}`;
    const media = read.flatMap((result) => (result.status === "fulfilled" ? result.value : []));
    for (const { path } of media) this.missing.delete(path);
    return media;
  }
}

/** A project with these files in its library. */
export function withMedia(project: Project, media: Media[]): Project {
  const known = new Set(project.media.map(({ path }) => path));
  const added = media.filter(({ path }) => !known.has(path) && known.add(path));
  return added.length ? { ...project, media: [...project.media, ...added] } : project;
}

export const editor = new Editor();
