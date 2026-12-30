<script lang="ts">
  import Plus from "@lucide/svelte/icons/plus";
  import Music from "@lucide/svelte/icons/music";
  import Video from "@lucide/svelte/icons/film";
  import X from "@lucide/svelte/icons/x";
  import Unlink from "@lucide/svelte/icons/unlink";
  import { addFiles, add, type Target } from "../lib/actions";
  import { command } from "../lib/backend";
  import { carried, follow } from "../lib/drag.svelte";
  import { editor } from "../lib/editor.svelte";
  import { clock } from "../lib/format";
  import { removeMedia, type Media } from "../lib/timeline";
  import Poster from "./Poster.svelte";

  let { dropTarget }: { dropTarget: () => Target | null } = $props();
  let importing = $state(false);
  const media = $derived(editor.project.media);
  const recordings = $derived(new Map(editor.replays.map((replay) => [replay.id, replay])));
  const others = $derived(editor.replays.filter((clip) => !media.some((item) => item.path === clip.id)));

  export async function choose() {
    importing = true;
    try {
      const ids = await command<string[]>("pick");
      if (ids.length) await addFiles(ids, editor.program.duration ? undefined : "end");
    } catch (error) { editor.notice = String(error); }
    finally { importing = false; }
  }

  function lift(press: PointerEvent, path: string, item?: Media) {
    follow(press, {
      move: ({ clientX, clientY }) => {
        carried.media = item ?? null;
        carried.kind = item && !item.video ? "audio" : "video";
        carried.x = clientX;
        carried.y = clientY;
      },
      drop: () => {
        const target = dropTarget();
        if (target) void addFiles([path], target);
      },
      end: () => (carried.media = carried.kind = null),
    });
  }

  // The library may contain years of recordings. Fetch only the visible rows.
  function preview(path: string, poster?: string) {
    return (img: HTMLImageElement) => {
      if (poster) return;
      const observer = new IntersectionObserver(([entry]) => {
        if (!entry.isIntersecting) return;
        observer.disconnect();
        command<string>("thumb", { path, time: 0 }).then(
          (jpeg) => { img.src = `data:image/jpeg;base64,${jpeg}`; },
          () => img.removeAttribute("src"),
        );
      });
      observer.observe(img);
      return () => observer.disconnect();
    };
  }
</script>

<section class="panel" aria-label="Media">
  <header>
    <h2>Media</h2>
    <button class="button" disabled={importing} onclick={choose}><Plus size={15} /> {importing ? "Opening…" : "Import"}</button>
  </header>
  <div class="list">
    {#each media as item (item.path)}
      {const replay = $derived(recordings.get(item.path))}
      {const missing = $derived(editor.missing.has(item.path))}
      {const name = $derived(replay?.name ?? item.name)}
      <div class="source" title={item.name}>
        <button class="row" disabled={missing} aria-label="Add {name} to timeline"
          onpointerdown={(e) => lift(e, item.path, item)}
          ondblclick={() => add([item], "end")}
          onkeydown={(e) => e.key === "Enter" && add([item], "end")}>
          <span class={["thumb", { sound: !item.video }]}>
            {#if missing}<Unlink size={18} />{:else if item.video}<Poster media={item} />{:else}<Music size={18} />{/if}
          </span>
          <span class="description">
            <strong>{name}</strong>
            <small>{missing ? "Missing file" : [clock(item.duration, false), item.video ? `${item.video.height}p` : "Audio"].join(" · ")}</small>
          </span>
        </button>
        {#if !missing}
          <button class="tool" title="Add {name} to timeline" onclick={() => add([item], "end")}><Plus size={16} /></button>
        {/if}
        {#if !replay || missing}
          <button class="tool" title="Remove {name} from this draft" onclick={() => editor.edit(removeMedia(editor.project, item.path))}><X size={15} /></button>
        {/if}
      </div>
    {/each}
    {#if others.length}
      <h3>{media.length ? "More replays" : "Replays"}</h3>
      {#each others as replay (replay.id)}
        <div class="source" title={replay.id}>
          <button class="row" disabled={replay.busy} aria-label="Add {replay.name} to timeline"
            onpointerdown={(e) => lift(e, replay.id)}
            ondblclick={() => addFiles([replay.id], "end")}
            onkeydown={(e) => e.key === "Enter" && addFiles([replay.id], "end")}>
            <span class="thumb">
              <Video size={18} />
              {#if !replay.busy}<img src={replay.poster} alt="" draggable="false" {@attach preview(replay.id, replay.poster)} />{/if}
            </span>
            <span class="description"><strong>{replay.name}</strong><small>{replay.busy ? "Finishing clip…" : replay.date}</small></span>
          </button>
          <button class="tool" title="Add {replay.name} to timeline" disabled={replay.busy} onclick={() => addFiles([replay.id], "end")}><Plus size={16} /></button>
        </div>
      {/each}
    {:else if !media.length}
      <p>Save a replay or import a video or sound from this computer.</p>
    {/if}
  </div>
  <footer>Double-click or drag to add</footer>
</section>

<style>
  section { display: flex; flex-direction: column; min-height: 0; }
  header, .source, .row { display: flex; align-items: center; }
  header { padding: 12px 12px 12px 16px; justify-content: space-between; border-bottom: 1px solid var(--line); }
  h2 { font-size: 18px; }
  h3 { color: var(--muted); font: 600 11px var(--mono); text-transform: uppercase; letter-spacing: .09em; margin: 16px 9px 5px; }
  .list { flex: 1; padding: 0 7px 8px; overflow: auto; }
  .source { padding: 0 3px 0 7px; border-radius: 7px; }
  .source:hover, .source:focus-within { background: var(--hover); }
  .row { flex: 1; min-width: 0; text-align: left; gap: 10px; padding: 7px 0; cursor: grab; }
  .row:disabled { color: var(--muted); }
  .thumb {
    position: relative; display: grid; place-items: center; flex: none;
    width: clamp(52px, 7vw, 96px); aspect-ratio: 16/9;
    background: var(--surface); color: var(--subtle); overflow: hidden; border-radius: 6px;
  }
  .thumb.sound { background: var(--audio-dark); color: var(--audio); }
  .thumb img { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: contain; pointer-events: none; }
  .thumb img:not([src]) { visibility: hidden; }
  .description { display: grid; gap: 2px; min-width: 0; }
  strong, small { display: block; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  strong { font-size: 13px; font-weight: 620; }
  small, p, footer { color: var(--muted); font-size: 11.5px; font-weight: 450; font-variant-numeric: tabular-nums; }
  p { margin: 12px 10px; font-size: 13px; }
  footer { padding: 10px 15px; border-top: 1px solid var(--line); }
  @media (max-height: 620px) { footer { display: none; } }
</style>
