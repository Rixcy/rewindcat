<script lang="ts">
  import { player } from "../lib/player.svelte";
  import type { Region } from "../lib/timeline";

  type Sides = [across: number, down: number];

  interface Props {
    region: Region;
    label: string;
    kind: "crop" | "blur";
    /** How few columns and rows of the picture to keep, to blur what is under it. */
    detail?: [columns: number, rows: number];
    selected?: boolean;
    /** Whether it can be moved and resized, or is only drawn. */
    editable?: boolean;
    /** Keeps its shape, so it can only be resized by its corners. */
    locked?: boolean;
    /** Pressed on these edges, or on the middle to move all of it. */
    onhold?: (event: PointerEvent, sides: Sides) => void;
    onselect?: () => void;
  }

  let { region, label, kind, detail, selected = false, editable = false, locked = false,
    onhold, onselect }: Props = $props();

  const CORNERS: Sides[] = [[-1, -1], [1, -1], [1, 1], [-1, 1]];
  const EDGES: Sides[] = [[0, -1], [1, 0], [0, 1], [-1, 0]];
  const cursor = ([across, down]: Sides) =>
    !across ? "ns-resize" : !down ? "ew-resize" : across === down ? "nwse-resize" : "nesw-resize";

  /** Shrinks the video under the box to a few pixels, which the page stretches back smoothly.
   * A backdrop filter fades out near its edges, which leaves text there readable. */
  function blur(canvas: HTMLCanvasElement) {
    const { screen } = player;
    const [columns, rows] = detail!;
    [canvas.width, canvas.height] = [columns, rows];
    const context = canvas.getContext("2d", { alpha: false })!;
    const scratch = document.createElement("canvas");
    const halves = scratch.getContext("2d", { alpha: false })!;
    const paint = () => {
      const { videoWidth, videoHeight } = screen;
      if (!videoWidth) return;
      const [across, down] = [region.width * videoWidth, region.height * videoHeight];
      // Halving averages every pixel. WebKit skips most of them in one big step.
      let scale = 2 ** Math.max(0, Math.ceil(Math.log2(Math.max(across / columns, down / rows))) - 1);
      [scratch.width, scratch.height] = [columns * scale, rows * scale];
      halves.drawImage(screen, region.x * videoWidth, region.y * videoHeight, across, down, 0, 0, scratch.width, scratch.height);
      for (; scale > 1; scale /= 2) {
        const [w, h] = [columns * scale, rows * scale];
        halves.drawImage(scratch, 0, 0, w, h, 0, 0, w / 2, h / 2);
      }
      context.drawImage(scratch, 0, 0, columns, rows, 0, 0, columns, rows);
    };
    let next = 0;
    const follow = () => {
      paint();
      next = screen.requestVideoFrameCallback(follow);
    };
    follow();
    return () => screen.cancelVideoFrameCallback(next);
  }
</script>

<div
  class={["box", kind, { selected, editable }]}
  style:left="{region.x * 100}%"
  style:top="{region.y * 100}%"
  style:width="{region.width * 100}%"
  style:height="{region.height * 100}%"
>
  {#if detail}<canvas {@attach blur}></canvas>{/if}
  {#if editable}
    <button
      aria-label={label}
      aria-pressed={selected}
      onpointerdown={(event) => onhold?.(event, [0, 0])}
      onfocus={onselect}
    ></button>
  {/if}
  {#if editable && selected}
    {#each locked ? CORNERS : [...EDGES, ...CORNERS] as sides (sides.join())}
      <div
        class={["handle", !sides[0] ? "across" : !sides[1] ? "down" : "corner"]}
        role="presentation"
        style:left="{(sides[0] + 1) * 50}%"
        style:top="{(sides[1] + 1) * 50}%"
        style:cursor={cursor(sides)}
        onpointerdown={(event) => onhold?.(event, sides)}
      ></div>
    {/each}
  {/if}
</div>

<style>
  .box {
    position: absolute;
    pointer-events: none;
  }
  .editable {
    pointer-events: auto;
    /* A dark edge under the light one shows up on any picture. */
    outline: 1.5px solid #fff;
    box-shadow: 0 0 0 3px rgb(0 0 0 / 0.45);
  }
  .blur.editable:not(.selected) {
    outline: 1.5px dashed #fff;
  }
  .selected {
    z-index: 1;
  }
  .blur.selected {
    outline-color: var(--accent);
  }
  canvas {
    position: absolute;
    width: 100%;
    height: 100%;
  }
  button {
    position: absolute;
    inset: 0;
    width: 100%;
    cursor: move;
    /* Focus selects a box, and its handles show that. */
    outline: none;
  }

  /* The whole edge can be grabbed, with a mark in the middle. */
  .handle {
    position: absolute;
    display: grid;
    place-items: center;
    width: 12px;
    height: 12px;
    translate: -50% -50%;
    touch-action: none;
  }
  .handle.across {
    width: 100%;
  }
  .handle.down {
    height: 100%;
  }
  .handle.corner {
    width: 20px;
    height: 20px;
  }
  .handle::before {
    content: "";
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: #fff;
    box-shadow: 0 0 0 1.5px rgb(0 0 0 / 0.55);
  }
  .handle.corner::before {
    width: 11px;
    height: 11px;
    border-radius: 3px;
  }
  .blur .handle::before {
    background: var(--accent);
  }
</style>
