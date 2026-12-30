<script lang="ts">
  import Pause from "@lucide/svelte/icons/pause";
  import Play from "@lucide/svelte/icons/play";
  import Music from "@lucide/svelte/icons/music";
  import StepBack from "@lucide/svelte/icons/step-back";
  import StepForward from "@lucide/svelte/icons/step-forward";
  import type { Snippet } from "svelte";
  import { copies } from "../lib/copies.svelte";
  import { follow } from "../lib/drag.svelte";
  import { editor } from "../lib/editor.svelte";
  import { clock } from "../lib/format";
  import { player } from "../lib/player.svelte";
  import {
    blurTimes, mediaFor, reshape, setBlur, setCrop, shareRatio, SMALLEST_BLUR, SMALLEST_CROP,
    videoClip, WHOLE, type Region, type VideoClip,
  } from "../lib/timeline";
  import Box from "./Box.svelte";
  import ToolOptions from "./ToolOptions.svelte";

  let { empty, corner }: { empty: Snippet; corner: Snippet } = $props();

  const first = $derived(editor.project.video.clips[0]);
  /** The clip on screen, which also decides what the tools work on. */
  const clip = $derived(videoClip(editor.project, player.clip) ?? first);
  const tool = $derived(clip ? editor.tool : null);

  /** What is being drawn, moved or resized, before the edit is made. */
  let held = $state.raw<{ id: string; region: Region } | null>(null);
  const now = (id: string, region: Region) => (held?.id === id ? held.region : region);

  const crop = $derived(now("crop", clip?.crop ?? WHOLE));
  /** The part of the picture to show: all of it while cropping, or else what will be exported. */
  const view = $derived(tool === "crop" ? WHOLE : crop);

  function sizeOf(clip: VideoClip, { width, height }: Region) {
    const video = mediaFor(editor.project, clip).video!;
    return { width: video.width * width, height: video.height * height };
  }
  const shapeOf = (clip: VideoClip, region: Region) => {
    const { width, height } = sizeOf(clip, region);
    return width / height;
  };
  // Exports take the shape of the first clip and fit the others inside it.
  const shape = $derived(
    !clip ? 16 / 9 : tool === "crop" ? shapeOf(clip, WHOLE) : shapeOf(first, first.crop ?? WHOLE),
  );
  const fit = $derived(clip ? shapeOf(clip, view) / shape : 1);

  let picture = $state<HTMLElement>();

  const blurs = $derived.by(() => {
    if (!clip) return [];
    // A split can leave a box's whole time on the other side.
    const boxes = (clip.blurs ?? []).flatMap((blur) => {
      const { start, end } = blurTimes(clip, blur);
      const active = player.moment >= start && player.moment < end;
      return end > start ? { blur, id: blur.id, active, region: now(blur.id, blur) } : [];
    });
    if (held?.id === "new") boxes.push({ blur: { id: "new", ...held.region }, id: "new", active: true, region: held.region });
    return boxes.filter(({ active }) => active || tool === "blur");
  });

  /** Cells twice as wide as the blur in RenderMedia.cs, so exports look like the preview. */
  function detail(box: Region): [number, number] {
    const { width, height } = sizeOf(clip, box);
    const frame = sizeOf(clip, crop);
    const side = Math.min(frame.width, frame.height);
    const strength = Math.min(side / 5, Math.max(side / 50, Math.min(width, height) / 5));
    const cells = (length: number) => Math.max(1, Math.round(length / strength / 2));
    return [cells(width), cells(height)];
  }

  function hold(press: PointerEvent, id: string, region: Region, sides: [number, number]) {
    if (press.button !== 0) return;
    press.stopPropagation();
    player.pause();
    const { id: clipId, blurs } = clip;
    const cropping = id === "crop";
    const ratio = cropping ? shareRatio(mediaFor(editor.project, clip), editor.project.aspect) : undefined;
    const bounds = picture!.getBoundingClientRect();
    follow(press, {
      move: (_, dx, dy) => {
        const by: [number, number] = [dx / bounds.width, dy / bounds.height];
        held = { id, region: reshape(region, sides, by, cropping ? SMALLEST_CROP : SMALLEST_BLUR, ratio) };
      },
      drop: () => {
        const { region } = held!;
        const blur = blurs?.find((blur) => blur.id === id);
        if (cropping) editor.edit(setCrop(editor.project, clipId, region));
        else if (blur) editor.edit(setBlur(editor.project, clipId, { ...blur, ...region }));
      },
      end: () => (held = null),
    }, 1);
  }

  /** Draws a new box between two points. A press beside the picture starts at its edge. */
  function draw(press: PointerEvent) {
    if (press.button !== 0 || tool !== "blur") return;
    editor.blur = null;
    player.pause();
    const { id: clipId } = clip;
    const bounds = picture!.getBoundingClientRect();
    const { x, y, width, height } = view;
    const point = ({ clientX, clientY }: PointerEvent) => [
      Math.min(x + width, Math.max(x, (clientX - bounds.left) / bounds.width)),
      Math.min(y + height, Math.max(y, (clientY - bounds.top) / bounds.height)),
    ];
    const [fromX, fromY] = point(press);
    follow(press, {
      move: (event) => {
        const [toX, toY] = point(event);
        held = {
          id: "new",
          region: {
            x: Math.min(fromX, toX),
            y: Math.min(fromY, toY),
            width: Math.abs(toX - fromX),
            height: Math.abs(toY - fromY),
          },
        };
      },
      drop: () => {
        const { region } = held!;
        if (region.width < SMALLEST_BLUR || region.height < SMALLEST_BLUR) return;
        const id = crypto.randomUUID();
        editor.edit(setBlur(editor.project, clipId, { id, ...region }));
        editor.blur = id;
      },
      end: () => (held = null),
    });
  }

  function mount(stage: HTMLElement) {
    stage.append(...player.screens.map(({ element }) => element));
  }
</script>

<section class="panel" aria-label="Preview">
  {#if tool}<ToolOptions {clip} size={sizeOf(clip, crop)} />{/if}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class={["stage", { drawing: tool === "blur" }]} onpointerdown={draw}>
    <div
      class={["screen", { editing: tool }]}
      style:--shape={shape}
      hidden={!editor.program.duration}
    >
      <div
        class={["frame", { cropping: tool === "crop" }]}
        style:width="{Math.min(1, fit) * 100}%"
        style:height="{Math.min(1, 1 / fit) * 100}%"
      >
        <div
          class="picture"
          bind:this={picture}
          style:left="{(-view.x / view.width) * 100}%"
          style:top="{(-view.y / view.height) * 100}%"
          style:width="{100 / view.width}%"
          style:height="{100 / view.height}%"
        >
          <div class="videos" {@attach mount}></div>
          {#each blurs as { blur, id, active, region }, index (id)}
            <Box
              kind="blur"
              label="Blur box {index + 1}"
              {region}
              detail={active ? detail(region) : undefined}
              editable={tool === "blur"}
              selected={id === "new" || editor.blur === id}
              onselect={() => (editor.blur = id)}
              onhold={(event, sides) => { editor.blur = id; hold(event, id, blur, sides); }}
            />
          {/each}
          {#if tool === "crop"}
            <div class="shade">
              <div
                style:left="{crop.x * 100}%"
                style:top="{crop.y * 100}%"
                style:width="{crop.width * 100}%"
                style:height="{crop.height * 100}%"
              ></div>
            </div>
            <Box
              kind="crop"
              label="Crop"
              region={crop}
              editable
              selected
              locked={!!editor.project.aspect && editor.project.aspect !== "free"}
              onhold={(event, sides) => hold(event, "crop", crop, sides)}
            />
          {/if}
        </div>
      </div>
    </div>
    {#if !editor.program.duration}
      {@render empty()}
    {:else if !first}
      <p class="audio"><Music size={36} />Audio only</p>
    {:else if player.waiting}
      <p>
        {#if editor.missing.has(player.waiting.path)}
          {player.waiting.name} has been moved or deleted
        {:else if copies.failed.has(player.waiting.path)}
          Cannot preview {player.waiting.name}
        {:else}
          Getting {player.waiting.name} ready to play,
          {Math.floor((copies.progress.get(player.waiting.path) ?? 0) * 100)}%
        {/if}
      </p>
    {/if}
  </div>
  <div class="controls">
    <time>{clock(player.time)} <span>/ {clock(editor.program.duration)}</span></time>
    <div class="transport">
      <button title="Back one frame (←)" onclick={() => player.step(-1)}>
        <StepBack size={18} />
      </button>
      <button
        class="play"
        title={player.playing ? "Pause (Space)" : "Play (Space)"}
        disabled={!editor.program.duration}
        onclick={() => player.toggle()}
      >
        {#if player.playing}
          <Pause size={18} fill="currentColor" strokeWidth={0} />
        {:else}
          <Play size={18} fill="currentColor" strokeWidth={0} />
        {/if}
      </button>
      <button title="Forward one frame (→)" onclick={() => player.step(1)}>
        <StepForward size={18} />
      </button>
    </div>
    <div class="corner">{@render corner()}</div>
  </div>
</section>

<style>
  section {
    display: flex;
    flex-direction: column;
    min-width: 0;
    min-height: 0;
  }
  .stage {
    position: relative;
    container-type: size;
    display: grid;
    place-items: center;
    flex: 1;
    min-height: 0;
    margin: 8px 8px 0;
    border-radius: 7px;
    background: #040408;
    overflow: hidden;
  }
  .screen {
    --room: 0px;
    position: relative;
    isolation: isolate;
    display: grid;
    place-items: center;
    width: min(100cqw - var(--room), (100cqh - var(--room)) * var(--shape));
    aspect-ratio: var(--shape);
    background: #000;
  }
  /* Keeps the handles at the sides of the picture within reach. */
  .screen.editing {
    --room: 24px;
  }
  .frame {
    position: relative;
    overflow: hidden;
  }
  .frame.cropping {
    overflow: visible;
  }
  .picture {
    position: absolute;
  }
  .drawing {
    cursor: crosshair;
    touch-action: none;
  }
  .videos {
    position: absolute;
    inset: 0;
    z-index: 0;
  }
  .shade {
    position: absolute;
    inset: 0;
    overflow: hidden;
    pointer-events: none;
  }
  .shade div {
    position: absolute;
    box-shadow: 0 0 0 100vmax rgb(4 4 8 / 0.68);
  }
  .videos :global(video) {
    position: absolute;
    inset: 0;
    width: 100%;
    height: 100%;
    background: #000;
    object-fit: contain;
  }

  .stage p {
    position: absolute;
    inset: 0;
    z-index: 2;
    display: grid;
    place-items: center;
    background: #000;
    color: var(--muted);
    font-variant-numeric: tabular-nums;
  }
  .audio { align-content: center; gap: 12px; }

  .controls {
    display: grid;
    grid-template-columns: 1fr auto 1fr;
    align-items: center;
    padding: 8px 12px;
  }
  time {
    font: 600 13px var(--mono);
  }
  time span {
    color: var(--muted);
    font-weight: 400;
  }
  .transport {
    display: flex;
    align-items: center;
    gap: 6px;
  }
  .transport button {
    display: grid;
    place-items: center;
    width: 34px;
    height: 34px;
    border-radius: 50%;
    color: var(--muted);
  }
  .transport button:hover:not(:disabled) {
    background: var(--raised);
    color: var(--text);
  }
  .transport .play {
    width: 40px;
    height: 40px;
    background: var(--primary);
    color: var(--on-accent);
  }
  .transport .play:hover:not(:disabled) {
    background: var(--primary);
    filter: brightness(1.13);
    color: var(--on-accent);
  }
  .play:disabled {
    opacity: 0.3;
  }
  .corner {
    justify-self: end;
  }
  @media (max-width: 950px) {
    time { font-size: 12px; }
    .transport { gap: 1px; }
    .controls { padding: 6px 8px; grid-template-columns: 1fr auto auto; gap: 12px; }
  }
</style>
