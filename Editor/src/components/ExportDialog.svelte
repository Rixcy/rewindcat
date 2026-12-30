<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import Copy from "@lucide/svelte/icons/copy";
  import Folder from "@lucide/svelte/icons/folder-open";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Plus from "@lucide/svelte/icons/plus";
  import Star from "@lucide/svelte/icons/star";
  import X from "@lucide/svelte/icons/x";
  import { tick, untrack } from "svelte";
  import { command, type Draft, type Options, type Preset, type Run } from "../lib/backend";
  import { editor } from "../lib/editor.svelte";
  import { clock, megabytes } from "../lib/format";
  import { defaults, preset, summary } from "../lib/presets";
  import { mediaFor } from "../lib/timeline";
  import PresetForm from "./PresetForm.svelte";

  let { draft, options, runs }: { draft: Draft; options: Options; runs: Run[] } = $props();
  let dialog: HTMLDialogElement;
  let destination = $state(untrack(() => draft.destination));
  let presets = $state(untrack(() => draft.presets ?? defaults.map((p) => ({ ...p }))));
  let editing = $state<Preset | null>(null);
  let selected = $state<string[]>([]);
  let name = $state("Cut");
  let burn = $state(false);
  let transcribe = $state(false);
  let starting = $state(false);
  let copied = $state("");
  let error = $state("");
  const video = $derived(!!editor.program.video.length);
  const sound = $derived(!!editor.program.audio.length || editor.program.video.some((s) => s.gain > 0));
  const clean = $derived(editor.program.video.some((s) => !mediaFor(editor.project, s).burned));
  const available = (p: Preset) => p.format === "m4a" ? sound : video;
  const picked = $derived(presets.filter((p) => selected.includes(p.id) && available(p)));
  const canBurn = $derived(sound && clean && picked.some((p) => p.format !== "m4a"));
  const busy = $derived(starting || runs.some((run) => !run.finished));
  const existing = $derived(presets.some((p) => p.id === editing?.id));
  const title = $derived(editing ? existing ? "Edit preset" : "New preset"
    : busy ? "Rendering cut" : runs.length ? runs[0].clip ? "Saved to Clips" : "Export results" : "Export cut");

  export function showing() { return dialog.open; }

  export function show(save: boolean) {
    editing = null;
    copied = error = "";
    transcribe = sound && options.settings.transcribe;
    burn = transcribe && clean && options.settings.burn;
    const possible = presets.filter(available);
    selected = possible.filter((p) => p.favourite).map((p) => p.id);
    if (!selected.length && possible.length) {
      selected = [(possible.find((p) => p.id === options.settings.exportFormat) ?? possible[0]).id];
    }
    dialog.showModal();
    if (save) void render(true);
  }

  async function update(next: Preset[]) {
    try {
      await command("presets", { presets: next });
      presets = next;
      editing = null;
      error = "";
    } catch (reason) { error = String(reason); }
  }

  function savePreset(value: Preset | null) {
    if (!value) return update(presets.filter((p) => p.id !== editing!.id));
    if (presets.some((p) => p.id !== value.id && p.name.toLowerCase() === value.name.toLowerCase())) {
      error = "Give this preset a different name.";
      return;
    }
    if (!selected.includes(value.id)) selected.push(value.id);
    return update(existing ? presets.map((p) => p.id === value.id ? value : p) : [value, ...presets]);
  }

  function star(item: Preset) {
    if (!item.favourite && !selected.includes(item.id)) selected.push(item.id);
    return update(presets.map((p) => p.id === item.id ? { ...p, favourite: !p.favourite } : p));
  }

  async function changeFolder() {
    try { destination = await command<string>("destination"); }
    catch (reason) { error = String(reason); }
  }

  async function render(library: boolean) {
    const { video, audio } = editor.program;
    starting = true;
    error = "";
    try {
      await command("render", { library, name: library ? "Cut" : name.trim(), video, audio,
        transcribe: sound && transcribe, burn: burn && (library || canBurn), presets: library ? [] : picked });
    } catch (reason) { error = String(reason); }
    finally { starting = false; }
  }

  async function action(method: string, id = "") {
    error = "";
    try {
      await command(method, { id });
      if (method === "copy") copied = id;
    } catch (reason) { error = String(reason); }
  }

  async function edit(value: Preset) {
    error = "";
    editing = value;
    await tick();
    dialog.querySelector("input")?.select();
  }

  function close() {
    if (editing) { editing = null; error = ""; return; }
    if (!busy && runs.length) void action("clear");
    dialog.close();
  }
</script>

<dialog bind:this={dialog} aria-labelledby="export-heading" oncancel={(e) => { e.preventDefault(); close(); }}>
  <header>
    <h2 id="export-heading">{title}</h2>
    {#if !editing && !runs.length}<time>{clock(editor.program.duration)}</time>{/if}
    <button class="tool" title="Close" onclick={close}><X size={19} /></button>
  </header>
  {#if editing}
    <PresetForm initial={editing} {existing} save={savePreset} cancel={close} />
  {:else if runs.length || starting}
    <div class="results" aria-live="polite">
      {#each runs as run (run.id)}
        <div class="result">
          <div>
            <strong title={run.fileName || run.name}>{run.fileName || run.name}</strong>
            {#if run.fileName}
              <small>{megabytes(run.bytes)}{run.height ? ` · ${run.height}p · ${+run.fps.toFixed(2)} fps` : " · Audio"}</small>
            {:else if !run.finished}
              <small>{run.progress == null ? "Queued" : `${Math.floor(run.progress * 100)}%`}</small>
              <progress max="1" value={run.progress ?? 0}></progress>
            {/if}
            {#if run.error}<p class={{ error: run.error !== "Cancelled" }}>{run.error}</p>{/if}
          </div>
          {#if run.fileName}
            <button class="button" onclick={() => action("copy", run.id)}>
              {#if copied === run.id}<Check size={15} />Copied{:else}<Copy size={15} />Copy{/if}
            </button>
            <button class="tool" title="Show in {options.mac ? 'Finder' : 'Explorer'}" onclick={() => action("reveal", run.id)}><Folder size={17} /></button>
          {:else if !run.finished}
            <button class="button" onclick={() => action("cancel", run.id)}>Cancel</button>
          {/if}
        </div>
      {/each}
    </div>
    <footer>
      {#if busy}<p>You can close this window while Rewind Cat finishes.</p>
      {:else if runs[0]?.clip}
        <button class="button" onclick={() => { const id = runs[0].clip!; close(); options.showClip(id); }}>View in Clips</button>
      {:else}
        <button class="button" onclick={() => action("clear")}>Back to presets</button>
      {/if}
      <button class="button primary" onclick={close}>{busy ? "Hide" : "Done"}</button>
    </footer>
  {:else}
    <label class="name">File name<input type="text" maxlength="56" bind:value={name} /></label>
    <div class="line"><strong>Presets</strong><button class="tool add" disabled={presets.length >= 12} onclick={() => edit(preset(crypto.randomUUID(), "New preset"))}><Plus size={15} />New preset</button></div>
    <div class="profiles">
      {#each presets as p (p.id)}
        <div class={["profile", { chosen: picked.includes(p) }]}>
          <label>
            <input type="checkbox" disabled={!available(p)} value={p.id} bind:group={selected} />
            <strong>{p.name}</strong><small>{summary(p)}</small>
          </label>
          <button class="tool star" aria-pressed={p.favourite} title="Always select {p.name}" onclick={() => star(p)}>
            <Star size={15} fill={p.favourite ? "currentColor" : "none"} />
          </button>
          <button class="tool" title="Edit {p.name}" onclick={() => edit(p)}><Pencil size={14} /></button>
        </div>
      {/each}
    </div>
    <p>Star presets to select them next time. Each file uses the edited mix.</p>
    <div class="destination">
      <Folder size={16} /><span dir="auto" title={destination}>{destination}</span>
      <button class="button" onclick={changeFolder}>Choose…</button>
    </div>
    {#if sound}
      <div class="captions">
        <label><input type="checkbox" bind:checked={transcribe} />Save transcript (.txt)</label>
        {#if canBurn}<label><input type="checkbox" bind:checked={burn} />Burn in captions</label>{/if}
      </div>
      {#if options.settings.censorSwearing}
        <p>Censor swearing is on. Captions already in the picture won’t change.</p>
      {/if}
    {/if}
    <footer>
      <p>{!picked.length ? "Choose a preset." : "Saved on this device"}</p>
      <button class="button primary" disabled={!name.trim() || !picked.length} onclick={() => render(false)}>
        Export {picked.length === 1 ? "1 file" : `${picked.length} files`}
      </button>
    </footer>
  {/if}
  {#if error}<p class="error" role="alert">{error}</p>{/if}
</dialog>

<style>
  dialog {
    width: min(550px, 95vw); max-height: calc(100vh - 32px); padding: 20px 24px;
    background: var(--surface); color: var(--text); border: 1px solid var(--border); border-radius: 14px;
    box-shadow: var(--shadow); overflow: auto;
  }
  dialog::backdrop { background: #050510b8; backdrop-filter: blur(5px); }
  header, footer, .line, label, .destination, .profile, .captions, .result {
    display: flex; gap: 10px; align-items: center;
  }
  header { margin: 0 -5px 16px 0; }
  header .tool { margin-left: auto; }
  h2 { font-size: 21px; }
  time { color: var(--muted); font: 12px var(--mono); }
  strong { font-weight: 570; }
  small, p { font-size: 12px; color: var(--muted); }
  .name { font-weight: 550; white-space: nowrap; gap: 18px; }
  .line { justify-content: space-between; margin: 12px 0 5px; }
  .add { width: auto; color: var(--accent); padding: 0 8px; }
  .profiles {
    --row: 39px;
    max-height: max(117px, 100vh - 387px);
    max-height: max(117px, round(down, 100vh - 387px, var(--row)));
    overflow: auto;
    margin-bottom: 8px;
  }
  .profile { gap: 1px; padding: 0 5px 0 11px; border-radius: 6px; }
  .profile:hover { background: var(--panel); }
  .profile.chosen { background: var(--wash); }
  .profile label { flex: 1; height: var(--row); min-width: 0; cursor: pointer; padding-right: 8px; }
  .profile label:has(:disabled) { opacity: .55; cursor: default; }
  .profile small { white-space: nowrap; margin-left: auto; font-variant-numeric: tabular-nums; }
  strong, .destination span { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .star[aria-pressed="true"] { color: var(--accent); }
  .destination { color: var(--muted); margin: 16px 0; font-size: 12px; }
  .destination button { margin-left: auto; color: var(--text); }
  .captions { gap: 24px; }
  .captions label { cursor: pointer; }
  .result { padding: 13px 0; }
  .result + .result { border-top: 1px solid var(--line); }
  .result > div { display: grid; gap: 4px; flex: 1; min-width: 0; }
  progress { width: 100%; height: 5px; }
  footer { margin-top: 18px; padding-top: 15px; justify-content: space-between; border-top: 1px solid var(--line); }
  footer .primary { height: 36px; padding: 0 16px; }
  p[role="alert"] { margin-top: 12px; }
</style>
