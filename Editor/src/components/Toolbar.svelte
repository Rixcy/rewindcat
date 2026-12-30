<script lang="ts">
  import AudioLines from "@lucide/svelte/icons/audio-lines";
  import MarkIn from "@lucide/svelte/icons/arrow-right-from-line";
  import MarkOut from "@lucide/svelte/icons/arrow-left-from-line";
  import Crop from "@lucide/svelte/icons/crop";
  import Eraser from "@lucide/svelte/icons/eraser";
  import EyeOff from "@lucide/svelte/icons/eye-off";
  import Redo from "@lucide/svelte/icons/redo-2";
  import Scissors from "@lucide/svelte/icons/scissors";
  import Trash from "@lucide/svelte/icons/trash-2";
  import Undo from "@lucide/svelte/icons/undo-2";
  import Volume from "@lucide/svelte/icons/volume-2";
  import VolumeX from "@lucide/svelte/icons/volume-x";
  import ZoomIn from "@lucide/svelte/icons/zoom-in";
  import ZoomOut from "@lucide/svelte/icons/zoom-out";
  import * as actions from "../lib/actions";
  import { editor } from "../lib/editor.svelte";
  import { change, mediaFor } from "../lib/timeline";
  import { view } from "../lib/view.svelte";

  const clip = $derived(editor.selection?.clip);
  const hasSound = $derived(
    !!clip && mediaFor(editor.project, clip).audio && !("detached" in clip && clip.detached),
  );
  const volume = $derived(clip && !clip.muted ? clip.volume : 0);
  const canDetach = $derived(hasSound && editor.selection?.kind === "video");
  const canFrame = $derived(!!editor.project.video.clips.length);
  const box = $derived(actions.selectedBlur());
  const canCut = $derived(!!actions.clipToSplit());

  function setVolume(volume: number) {
    // Settles on the original loudness when it is close.
    if (Math.abs(volume - 1) < 0.06) volume = 1;
    editor.edit(change(editor.project, clip!.id, { volume, muted: false }), `volume ${clip!.id}`);
  }

  /** Gives the keyboard back to the shortcuts when a slider is let go. */
  function release(event: PointerEvent & { currentTarget: HTMLElement }) {
    event.currentTarget.blur();
  }
</script>

<div class="toolbar" role="toolbar" aria-label="Edit">
  <button
    class="icon"
    title="Undo (⌘/Ctrl+Z)"
    disabled={!editor.canUndo}
    onclick={() => editor.undo()}
  >
    <Undo size={17} />
  </button>
  <button
    class="icon"
    title="Redo (⌘/Ctrl+Shift+Z)"
    disabled={!editor.canRedo}
    onclick={() => editor.redo()}
  >
    <Redo size={17} />
  </button>
  <hr />
  <button class="trim" title="Trim start to playhead (I)" disabled={!canCut} onclick={() => actions.trimHere("start")}>
    <MarkIn size={16} /><span>In</span>
  </button>
  <button class="trim" title="Trim end to playhead (O)" disabled={!canCut} onclick={() => actions.trimHere("end")}>
    <MarkOut size={16} /><span>Out</span>
  </button>
  <button
    title="Split at the playhead (S)"
    disabled={!canCut}
    onclick={actions.split}
  >
    <Scissors size={16} /><span>Split</span>
  </button>
  <button title={box ? "Delete blur box (Del)" : "Delete clip (Del)"} disabled={!clip && !box} onclick={actions.remove}>
    <Trash size={16} /><span>Delete</span>
  </button>
  <hr />
  <div class={["volume", !hasSound && "disabled"]}>
    <button
      class="icon"
      title={clip?.muted ? "Unmute clip (M)" : "Mute clip (M)"}
      disabled={!hasSound}
      onclick={actions.toggleMute}
    >
      {#if hasSound && !volume}<VolumeX size={17} />{:else}<Volume size={17} />{/if}
    </button>
    <input
      type="range"
      min="0"
      max="2"
      step="0.01"
      aria-label="Volume"
      disabled={!hasSound}
      value={hasSound ? volume : 1}
      style:--fill="{(hasSound ? volume : 1) * 50}%"
      oninput={(event) => setVolume(event.currentTarget.valueAsNumber)}
      onchange={() => editor.endGesture()}
      onpointerup={release}
    />
    <output>{hasSound ? `${Math.round(volume * 100)}%` : ""}</output>
  </div>
  <button title="Detach audio onto individual tracks" disabled={!canDetach} onclick={actions.detach}>
    <AudioLines size={16} /><span>Detach audio</span>
  </button>
  <hr />
  <button
    class="mode"
    title="Crop or make vertical (C)"
    aria-pressed={canFrame && editor.tool === "crop"}
    disabled={!canFrame}
    onclick={() => actions.toggleTool("crop")}
  >
    <Crop size={16} /><span>Crop</span>
  </button>
  <button
    class="mode"
    title="Blur part of the picture (B)"
    aria-pressed={canFrame && editor.tool === "blur"}
    disabled={!canFrame}
    onclick={() => actions.toggleTool("blur")}
  >
    <EyeOff size={16} /><span>Blur</span>
  </button>

  <div class="space"></div>
  <button
    title="Clear the timeline and keep the source files"
    disabled={!editor.project.video.clips.length && !editor.project.audio.length}
    onclick={actions.clear}
  >
    <Eraser size={16} /><span>Clear</span>
  </button>
  <hr />
  <button class="icon" title="Zoom out" onclick={() => (view.level -= 0.15)}>
    <ZoomOut size={17} />
  </button>
  <input
    type="range"
    min="0"
    max="1"
    step="0.01"
    aria-label="Zoom"
    bind:value={view.level}
    style:--fill="{Math.max(0, view.level) * 100}%"
    onpointerup={release}
  />
  <button class="icon" title="Zoom in (Ctrl+scroll)" onclick={() => (view.level += 0.15)}>
    <ZoomIn size={17} />
  </button>
  <button
    title="Show the whole timeline"
    aria-pressed={view.fitted}
    disabled={view.fitted}
    onclick={() => {
      view.glide();
      view.fit();
    }}
  >
    Fit
  </button>
</div>

<style>
  .toolbar {
    display: flex;
    align-items: center;
    flex: none;
    gap: 2px;
    padding: 8px 10px;
    border-bottom: 1px solid var(--line);
    white-space: nowrap;
  }
  button {
    display: flex;
    align-items: center;
    gap: 6px;
    height: 32px;
    padding: 0 10px;
    border-radius: 7px;
    color: var(--text);
  }
  button.icon {
    width: 32px;
    padding: 0;
    justify-content: center;
  }
  button:hover:not(:disabled) {
    background: var(--raised);
    color: var(--accent);
  }
  button:disabled {
    color: var(--faint);
  }
  .mode[aria-pressed="true"] {
    background: var(--wash);
    color: var(--highlight);
    box-shadow: var(--selected);
  }
  hr {
    width: 1px;
    height: 18px;
    margin: 0 6px;
    border: 0;
    background: var(--line);
  }
  .volume {
    --accent: var(--audio);
    display: flex;
    align-items: center;
  }
  .volume.disabled {
    opacity: 0.45;
  }
  output {
    width: 44px;
    padding-left: 8px;
    color: var(--muted);
    font-size: 12px;
    font-variant-numeric: tabular-nums;
  }
  input {
    width: 92px;
  }
  .space {
    flex: 1;
  }
  @media (max-width: 1120px) {
    button { padding: 0 7px; }
    input { width: 68px; }
    .trim span { display: none; }
  }
  @media (max-width: 970px) {
    button span { display: none; }
    button { padding: 0 8px; }
  }
</style>
