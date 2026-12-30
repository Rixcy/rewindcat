<script lang="ts">
  import Trash from "@lucide/svelte/icons/trash-2";
  import * as actions from "../lib/actions";
  import { editor } from "../lib/editor.svelte";
  import { clock } from "../lib/format";
  import {
    blurEverywhere, blurTimes, find, setAspect, setBlur, type Aspect, type VideoClip,
  } from "../lib/timeline";

  let { clip, size }: { clip: VideoClip; size: { width: number; height: number } } = $props();

  const shapes: { aspect?: Aspect; name: string; title: string }[] = [
    { name: "Original", title: "Show the whole picture" },
    { aspect: "16:9", name: "16:9", title: "Widescreen" },
    { aspect: "9:16", name: "9:16", title: "Vertical, for Shorts, Reels and TikTok" },
    { aspect: "1:1", name: "1:1", title: "Square" },
    { aspect: "free", name: "Freeform", title: "Drag any edge" },
  ];

  const blur = $derived(actions.selectedBlur()?.blur);
  const timed = $derived(blur?.start != null || blur?.end != null);
  const range = $derived.by(() => {
    if (!blur || !timed) return "Whole clip";
    const { start, end } = blurTimes(clip, blur);
    const { at } = find(editor.project, clip.id)!;
    return `${clock(at + start - clip.start)} – ${clock(at + end - clip.start)}`;
  });

  function wholeClip() {
    const { start, end, ...always } = blur!;
    editor.edit(setBlur(editor.project, clip.id, always));
  }
</script>

<div class="options" role="toolbar" aria-label={editor.tool === "crop" ? "Crop" : "Blur"}>
  {#if editor.tool === "crop"}
    <div class="shapes" role="group" aria-label="Shape">
      {#each shapes as { aspect, name, title } (name)}
        <button
          {title}
          aria-pressed={editor.project.aspect === aspect}
          onclick={() => editor.edit(setAspect(editor.project, aspect))}
        >{name}</button>
      {/each}
    </div>
    <output>{Math.round(size.width)} × {Math.round(size.height)}</output>
  {:else if blur}
    <output class="range">{range}</output>
    <button title="Start the blur at this frame" onclick={() => actions.timeBlur("start")}>Start here</button>
    <button title="End the blur after this frame" onclick={() => actions.timeBlur("end")}>End here</button>
    {#if timed}<button title="Blur from the start to the end of the clip" onclick={wholeClip}>Whole clip</button>{/if}
    {#if editor.project.video.clips.length > 1}
      <button
        title="Put this box on every video clip, for as long as each one lasts"
        onclick={() => editor.edit(blurEverywhere(editor.project, blur))}
      >All clips</button>
    {/if}
    <button class="icon" title="Delete blur box (Del)" onclick={actions.remove}><Trash size={15} /></button>
  {:else}
    <p>Drag across the picture to blur part of it.</p>
  {/if}
  <button class="done" title="Close (Esc)" onclick={() => { editor.tool = editor.blur = null; }}>Done</button>
</div>

<style>
  .options {
    display: flex;
    align-items: center;
    gap: 4px;
    min-height: 30px;
    margin: 8px 8px 0;
    white-space: nowrap;
  }
  .shapes {
    display: flex;
    gap: 2px;
    padding: 2px;
    border: 1px solid var(--line);
    border-radius: 8px;
  }
  button {
    display: grid;
    place-items: center;
    height: 28px;
    padding: 0 10px;
    border-radius: 6px;
  }
  .shapes button {
    height: 24px;
    color: var(--muted);
  }
  button:hover {
    background: var(--raised);
    color: var(--text);
  }
  button[aria-pressed="true"] {
    background: var(--wash);
    color: var(--highlight);
    box-shadow: var(--selected);
  }
  .icon {
    width: 28px;
    padding: 0;
  }
  output, p {
    padding: 0 6px;
    color: var(--muted);
    font-size: 12px;
    font-variant-numeric: tabular-nums;
  }
  .range {
    color: var(--text);
  }
  .done {
    margin-left: auto;
    color: var(--accent);
  }
  @media (max-width: 950px) {
    button { padding: 0 7px; }
    output, p { padding: 0 3px; }
  }
</style>
