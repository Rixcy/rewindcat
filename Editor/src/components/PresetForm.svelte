<script lang="ts">
  import { untrack } from "svelte";
  import { defaults } from "../lib/presets";
  import type { Preset } from "../lib/backend";

  let { initial, existing, save, cancel }: {
    initial: Preset;
    existing: boolean;
    save: (value: Preset | null) => void;
    cancel: () => void;
  } = $props();
  let p = $state(untrack(() => ({ ...initial })));
  const standard = $derived(defaults.find((item) => item.id === p.id));
  const video = $derived(p.format !== "m4a");

  function submit(event: SubmitEvent) {
    event.preventDefault();
    save({ ...p, name: p.name.trim(), height: video ? p.height : null,
      fps: video ? p.fps : null, maxMegabytes: video ? p.maxMegabytes : null });
  }
</script>

<form onsubmit={submit}>
  <label>Name<input type="text" bind:value={p.name} required maxlength="40" /></label>
  <div class="field">Format
    <div role="group" aria-label="Format">
      {#each ["mp4", "mov", "mkv", "m4a"] as const as format}
        <button type="button" aria-pressed={p.format === format} onclick={() => p.format = format}>{format.toUpperCase()}</button>
      {/each}
    </div>
  </div>
  {#if video}
    <div class="field">Resolution
      <div role="group" aria-label="Resolution">
        {#each [null, 480, 720, 1080, 1440, 2160] as height}
          <button type="button" aria-pressed={p.height === height} onclick={() => p.height = height}>{height ? `${height}p` : "Source"}</button>
        {/each}
      </div>
    </div>
    <div class="field">Frames per second
      <div role="group" aria-label="Frames per second">
        {#each [null, 24, 30, 60, 120] as fps}
          <button type="button" aria-pressed={p.fps === fps} onclick={() => p.fps = fps}>{fps || "Source"}</button>
        {/each}
      </div>
    </div>
    <div class="limit">
      <label><input type="checkbox" checked={p.maxMegabytes !== null} onchange={(e) => p.maxMegabytes = e.currentTarget.checked ? 10 : null} />Limit file size</label>
      {#if p.maxMegabytes !== null}
        <label><input type="number" min="1" max="10000" step="0.1" required aria-label="Maximum megabytes" bind:value={p.maxMegabytes} /> MB</label>
      {/if}
    </div>
  {/if}
  {#if video && p.maxMegabytes !== null}
    <p>Rewind Cat adjusts quality and resolution to fit the limit.</p>
  {:else}
    <div class="field">Quality
      <div role="group" aria-label="Quality">
        {#each ["high", "medium", "low"] as const as quality}
          <button type="button" aria-pressed={p.quality === quality} onclick={() => p.quality = quality}>{quality[0].toUpperCase() + quality.slice(1)}</button>
        {/each}
      </div>
    </div>
  {/if}
  <footer>
    {#if standard}
      <button class="button" type="button" onclick={() => p = { ...standard!, favourite: p.favourite }}>Reset preset</button>
    {:else if existing}
      <button class="button danger" type="button" onclick={() => save(null)}>Remove preset</button>
    {/if}
    <button class="button cancel" type="button" onclick={cancel}>Cancel</button>
    <button class="button primary" disabled={!p.name.trim()}>Save preset</button>
  </footer>
</form>

<style>
  form { display: grid; gap: 16px; }
  label, .field { display: grid; gap: 6px; font-weight: 550; }
  [role="group"] { display: flex; gap: 2px; padding: 3px; background: var(--panel); border-radius: 8px; }
  [role="group"] button { height: 28px; border-radius: 6px; flex: 1; color: var(--muted); font-size: 12px; }
  [role="group"] button:hover { background: var(--hover); }
  [role="group"] button[aria-pressed="true"] { color: var(--highlight); background: var(--wash); box-shadow: var(--selected); }
  .limit, .limit label, footer { display: flex; gap: 8px; align-items: center; }
  .limit { justify-content: space-between; min-height: 34px; }
  .limit input[type="number"] { width: 90px; }
  .cancel { margin-left: auto; }
  footer { border-top: 1px solid var(--line); padding-top: 16px; }
  p { color: var(--muted); }
</style>
