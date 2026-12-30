<script lang="ts">
  import Clapperboard from "@lucide/svelte/icons/clapperboard";
  import Share from "@lucide/svelte/icons/share";
  import { untrack } from "svelte";
  import ExportDialog from "./components/ExportDialog.svelte";
  import Library from "./components/Library.svelte";
  import Poster from "./components/Poster.svelte";
  import Preview from "./components/Preview.svelte";
  import Timeline from "./components/Timeline.svelte";
  import * as actions from "./lib/actions";
  import { command, type Draft, type Options, type Run } from "./lib/backend";
  import { carried } from "./lib/drag.svelte";
  import { editor } from "./lib/editor.svelte";
  import { player } from "./lib/player.svelte";

  let { draft, options }: { draft: Draft; options: Options } = $props();
  let timeline = $state<Timeline>();
  let library = $state<Library>();
  let shelf = $state<HTMLElement>();
  let exporter = $state<ExportDialog>();
  let runs = $state.raw<Run[]>(untrack(() => draft.runs));
  const busy = $derived(runs.some((run) => !run.finished));
  const progress = $derived(runs.reduce((sum, run) => sum + (run.finished ? 1 : run.progress ?? 0), 0) / runs.length);
  const canExport = $derived(!!editor.program.video.length || !!editor.program.audio.length);
  let error = $state("");
  let saved = $state.raw<Draft["project"]>(null);

  $effect(() => {
    const { program, project } = editor;
    untrack(() => player.load(program));
    command("store", { project }).then(
      () => { saved = project; error = ""; },
      (reason) => error = `Draft not saved: ${reason}`,
    );
  });

  $effect(() => {
    if (!editor.notice) return;
    const timer = setTimeout(() => (editor.notice = null), 5000);
    return () => clearTimeout(timer);
  });

  export function batch(updated: Run[]) { runs = updated; }

  export async function drop({ ids, x, y }: { ids: string[]; x: number; y: number }) {
    if (exporter?.showing()) return;
    const items = await editor.read(ids);
    const bounds = shelf!.getBoundingClientRect();
    const inLibrary = x <= bounds.right && y <= bounds.bottom;
    const kind = items.some((item) => item.video) ? "video" : "audio";
    actions.add(items, inLibrary ? undefined : timeline?.dropTarget(x, y, kind) ?? "end");
  }

  function exportCut(save = false) {
    if ((canExport || runs.length) && !exporter?.showing()) {
      player.pause();
      exporter?.show(save);
    }
  }

  const shortcuts: Record<string, () => void> = {
    " ": () => player.toggle(),
    i: () => actions.trimHere("start"),
    o: () => actions.trimHere("end"),
    s: actions.split,
    m: actions.toggleMute,
    delete: actions.remove,
    backspace: actions.remove,
    c: () => actions.toggleTool("crop"),
    b: () => actions.toggleTool("blur"),
    escape: actions.escape,
    arrowleft: () => player.step(-1),
    arrowright: () => player.step(1),
    "shift+arrowleft": () => player.seek(player.time - 1),
    "shift+arrowright": () => player.seek(player.time + 1),
    home: () => player.seek(0),
    end: () => player.seek(editor.program.duration),
    "ctrl+z": () => editor.undo(),
    "ctrl+y": () => editor.redo(),
    "ctrl+shift+z": () => editor.redo(),
    "ctrl+e": () => exportCut(),
    "ctrl+s": () => { if (editor.program.video.length && !busy) exportCut(true); },
    "ctrl+o": () => library?.choose(),
  };

  function typing(event: Event) {
    return exporter?.showing() || event.composedPath()[0] instanceof HTMLInputElement;
  }

  function onkeydown(event: KeyboardEvent) {
    if (event.defaultPrevented || event.altKey || event.isComposing) return;
    const keys = [(event.ctrlKey || event.metaKey) && "ctrl", event.shiftKey && "shift", event.key.toLowerCase()];
    const pressed = keys.filter(Boolean).join("+");
    if (/^(f3|f5|f7|ctrl\+(shift\+)?[fgjpru])$/.test(pressed)) event.preventDefault();
    const shortcut = shortcuts[pressed];
    if (typing(event) || !shortcut) return;
    event.preventDefault();
    shortcut();
  }
</script>

<svelte:window {onkeydown} oncontextmenu={(event) => event.preventDefault()} />
<svelte:document oncopy={(event) => typing(event) || actions.copy(event)} onpaste={(event) => typing(event) || actions.paste(event)} />

<div class="studio">
  <div class="library" bind:this={shelf}>
    <Library bind:this={library} dropTarget={() => timeline?.dropTarget() ?? null} />
  </div>
  <Preview>
    {#snippet empty()}
      <div class="welcome">
        <Clapperboard size={32} strokeWidth={1.5} />
        <h1>Start a cut</h1>
        <p>Drag in a replay or import a video or sound.</p>
        <button class="button primary" onclick={() => library?.choose()}>Import media</button>
      </div>
    {/snippet}
    {#snippet corner()}
      <div class="actions">
        {#if saved === editor.project && (editor.canUndo || editor.canRedo || draft.project?.media.length)}
          <span class="saved" title={draft.anchor ? "Reopen this draft with Edit on the original replay" : "Reopen this draft with Editor"}>Draft saved</span>
        {/if}
        <button class="button save" disabled={!editor.program.video.length || busy}
          title="Save a new MP4 to Clips ({options.mac ? '⌘' : 'Ctrl+'}S)" onclick={() => exportCut(true)}>Save cut</button>
        <button class="button primary" disabled={!canExport && !runs.length}
          title="Export ({options.mac ? '⌘' : 'Ctrl+'}E)" onclick={() => exportCut()}>
          <Share size={15} />{busy ? `${Math.floor(progress * 100)}%` : runs.length ? "Results" : "Export"}
        </button>
      </div>
    {/snippet}
  </Preview>
  <div class="timeline"><Timeline bind:this={timeline} /></div>
</div>

<ExportDialog bind:this={exporter} {draft} {options} {runs} />

{#if carried.media}
  <div class="carried" style:transform="translate({carried.x}px, {carried.y}px)">
    {#if carried.media.video}<Poster media={carried.media} />{/if}
    <span>{carried.media.name}</span>
  </div>
{/if}

{#if editor.notice || error}
  <div class="notice" role="alert">{error || editor.notice}</div>
{/if}

<style>
  .studio {
    display: grid;
    grid-template: minmax(0, 1fr) auto / clamp(206px, 23.5vw, 314px) minmax(0, 1fr);
    gap: 12px; height: 100%; padding: 12px;
    background: var(--bg);
  }
  .library, .timeline { display: grid; grid-template-columns: minmax(0, 1fr); min-height: 0; }
  .timeline { grid-column: 1 / -1; }
  .actions { display: flex; align-items: center; gap: 8px; }
  .actions button { height: 34px; }
  .saved { font-size: 11.5px; color: var(--muted); white-space: nowrap; }
  @media (max-width: 1000px) { .saved { display: none; } }
  .welcome {
    display: grid; place-items: center; align-content: center; gap: 6px; width: 100%; height: 100%;
    color: var(--subtle); text-align: center; background: radial-gradient(ellipse at 50% 110%, #37122e, #090913 74%);
  }
  .welcome :global(svg) { color: var(--accent); }
  .welcome h1 { margin-top: 5px; color: var(--text); font-size: 22px; }
  @container (max-height: 175px) { .welcome :global(svg) { display: none; } }
  .welcome button { margin-top: 10px; }
  .carried {
    position: fixed; inset: 0 auto auto 0; z-index: 10; display: grid;
    width: 132px; margin: -20px 0 0 -30px; overflow: hidden; border-radius: 8px;
    background: var(--surface); box-shadow: 0 0 0 2px var(--accent), var(--shadow); pointer-events: none;
  }
  .carried span { padding: 4px 8px; overflow: hidden; font-size: 11px; text-overflow: ellipsis; white-space: nowrap; }
  .notice {
    position: fixed; bottom: 24px; left: 50%; z-index: 20; max-width: 560px;
    padding: 10px 16px; translate: -50%; border-radius: 9px; background: var(--text);
    color: var(--bg); box-shadow: var(--shadow); pointer-events: none; overflow-wrap: anywhere;
  }
</style>
