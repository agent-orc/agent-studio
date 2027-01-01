import { Raycaster, Vector2, type Camera, type InstancedMesh } from 'three';
export function picking(
  canvas: HTMLCanvasElement,
  camera: Camera,
  mesh: InstancedMesh,
  hover: (i: number, x: number, y: number) => void,
  select: (i: number) => void,
) {
  const events = new AbortController();
  const ray = new Raycaster();
  let down: PointerEvent | null = null,
    frame = 0;
  function pick(e: PointerEvent) {
    const r = canvas.getBoundingClientRect();
    ray.setFromCamera(
      new Vector2(
        (2 * (e.clientX - r.left)) / r.width - 1,
        1 - (2 * (e.clientY - r.top)) / r.height,
      ),
      camera,
    );
    return ray.intersectObject(mesh)[0]?.instanceId ?? -1;
  }
  function clear() {
    cancelAnimationFrame(frame);
    frame = 0;
    hover(-1, 0, 0);
  }
  const options = { signal: events.signal };
  canvas.addEventListener(
    'pointerdown',
    (e) => {
      down = down ? null : e;
      clear();
    },
    options,
  );
  canvas.addEventListener(
    'pointermove',
    (e) => {
      if (frame || e.buttons || e.pointerType === 'touch') return;
      frame = requestAnimationFrame(() => {
        frame = 0;
        hover(pick(e), e.clientX, e.clientY);
      });
    },
    options,
  );
  canvas.addEventListener(
    'pointerup',
    (e) => {
      if (down && Math.hypot(e.clientX - down.clientX, e.clientY - down.clientY) <= 5)
        select(pick(e));
      down = null;
    },
    options,
  );
  canvas.addEventListener('pointerleave', clear, options);
  canvas.addEventListener(
    'pointercancel',
    () => {
      down = null;
      clear();
    },
    options,
  );
  return () => {
    events.abort();
    cancelAnimationFrame(frame);
  };
}
