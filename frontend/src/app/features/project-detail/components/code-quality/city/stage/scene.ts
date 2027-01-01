import {
  BoxGeometry,
  Color,
  DirectionalLight,
  EdgesGeometry,
  Fog,
  Group,
  HemisphereLight,
  InstancedMesh,
  LineBasicMaterial,
  LineSegments,
  Matrix4,
  Mesh,
  MeshBasicMaterial,
  MeshLambertMaterial,
  PerspectiveCamera,
  PlaneGeometry,
  QuadraticBezierCurve3,
  Scene,
  TubeGeometry,
  Vector3,
  WebGLRenderer,
  PCFShadowMap,
} from 'three';
import { MapControls } from 'three/addons/controls/MapControls.js';
import { layout, type Rect } from '../layout';

import type { Picture } from '../model';
import { Tags } from './tags';
import { picking } from './picking';
import { frameCity } from './camera';

function palette(host: HTMLElement) {
  const style = getComputedStyle(host);
  return (key: string) => new Color(style.getPropertyValue('--studio-' + key).trim());
}
function boxes(length: number) {
  const mesh = new InstancedMesh(
    new BoxGeometry().translate(0, 0.5, 0),
    new MeshLambertMaterial(),
    length,
  );
  mesh.frustumCulled = false;
  mesh.receiveShadow = true;
  return mesh;
}
function plate(rects: Rect[], y: number, depth: number) {
  const objects = boxes(rects.length);
  rects.forEach(({ x, z, w, d }, i) =>
    objects.setMatrixAt(
      i,
      new Matrix4().makeScale(w, depth, d).setPosition(x + w / 2, y, z + d / 2),
    ),
  );
  return objects;
}
function clear(group: Group | Scene) {
  group.traverse((object) => {
    if (object instanceof Mesh || object instanceof LineSegments) {
      object.geometry.dispose();
      object.material.dispose();
      if (object instanceof InstancedMesh) object.dispose();
    }
  });
  group.clear();
}

export function draw(
  host: HTMLElement,
  labels: HTMLElement,
  initial: Picture,
  select: (path: string) => void,
  hover: (message: string, x: number, y: number) => void,
) {
  const canvas = document.createElement('canvas');
  const context = canvas.getContext('webgl2', { antialias: true, powerPreference: 'low-power' });
  if (!context) return null;
  const renderer = new WebGLRenderer({ canvas, context });
  const info = context.getExtension('WEBGL_debug_renderer_info');
  const software =
    info && /swiftshader|llvmpipe/i.test(context.getParameter(info.UNMASKED_RENDERER_WEBGL));
  // Preserve the native canvas at rest. SwiftShader benefits from a smaller drag buffer.
  const resolution = software ? 1 : Math.min(2, devicePixelRatio);
  renderer.setPixelRatio(resolution);
  renderer.shadowMap.enabled = !software;
  renderer.shadowMap.autoUpdate = false;
  renderer.shadowMap.type = PCFShadowMap;
  host.prepend(canvas);
  const scene = new Scene(),
    camera = new PerspectiveCamera(38, 1, 1, 1100);
  const controls = new MapControls(camera, canvas),
    motion = matchMedia('(prefers-reduced-motion: reduce)');
  Object.assign(controls, {
    enableDamping: !motion.matches,
    dampingFactor: 0.12,
    maxPolarAngle: 1.42,
    minDistance: 8,
    maxDistance: 470,
    zoomToCursor: true,
  });
  const sun = new DirectionalLight(),
    fill = new DirectionalLight(0xdfe8ff),
    sky = new HemisphereLight(0xffffff, 0xb9bfd0);
  sun.position.set(-46, 78, 34);
  sun.castShadow = true;
  sun.shadow.mapSize.set(2048, 2048);
  Object.assign(sun.shadow.camera, {
    left: -80,
    right: 80,
    top: 60,
    bottom: -60,
    near: 10,
    far: 220,
  });
  sun.shadow.camera.updateProjectionMatrix();
  sun.shadow.bias = -0.0006;
  sun.shadow.normalBias = 0.05;
  fill.position.set(60, 40, -50);
  const ground = new Mesh(
    new PlaneGeometry(1200, 1200).rotateX(-Math.PI / 2),
    new MeshBasicMaterial(),
  );
  ground.position.y = -0.92;
  const outline = new LineSegments(
    new EdgesGeometry(new BoxGeometry().translate(0, 0.5, 0)),
    new LineBasicMaterial(),
  );
  const arcs = new Group();
  const plan = layout(initial.buildings.map((b) => b.file));
  const buildings = boxes(plan.lots.length),
    blocks = plate(plan.blocks, -0.9, 0.6),
    plates = plate(plan.districts, -0.3, 0.3);
  buildings.castShadow = true;
  scene.add(sky, sun, fill, ground, blocks, plates, buildings, arcs, outline);
  const tags = new Tags(labels);
  const heights = new Float32Array(plan.lots.length);
  const indexes = new Map(initial.buildings.map((b, i) => [b.file.path, i]));
  const matrix = new Matrix4(),
    colour = new Color();
  let picture = initial,
    frame = 0,
    highlight = -1;
  let animation: ((now: number) => boolean) | undefined;
  function mark() {
    const i = highlight >= 0 ? highlight : (indexes.get(picture.selected ?? '') ?? -1);
    outline.visible = i >= 0;
    if (i < 0) return;
    const lot = plan.lots[i];
    outline.scale.set(lot.w + 0.06, heights[i] + 0.08, lot.d + 0.06);
    outline.position.set(lot.x, 0, lot.z);
  }
  function render(now: number) {
    frame = 0;
    if (animation && !animation(now)) animation = undefined;
    controls.update();
    renderer.render(scene, camera);
    tags.place(camera, heights);
    if (animation) invalidate();
  }
  function invalidate() {
    if (!frame) frame = requestAnimationFrame(render);
  }
  function cancelMove() {
    animation = undefined;
  }
  function drag() {
    cancelMove();
    if (software && renderer.getPixelRatio() === resolution) {
      renderer.setPixelRatio(0.64);
      invalidate();
    }
  }
  function settle() {
    if (software && renderer.getPixelRatio() !== resolution) {
      renderer.setPixelRatio(resolution);
      invalidate();
    }
  }
  controls.addEventListener('change', invalidate);
  controls.addEventListener('start', drag);
  controls.addEventListener('end', settle);

  function drawLinks(css: (key: string) => Color) {
    clear(arcs);
    const centres = new Map(
      plan.districts.map((d) => {
        const height = d.indices.reduce((h, i) => Math.max(h, heights[i]), 1);
        return [
          d.key,
          new Vector3(d.x + d.w / 2, picture.selected ? height * 0.6 : 1.5, d.z + d.d / 2),
        ];
      }),
    );
    const end = (key: string) => {
      const i = indexes.get(key);
      return i == null ? centres.get(key) : new Vector3(plan.lots[i].x, heights[i], plan.lots[i].z);
    };
    const max = picture.arcs.reduce((v, a) => Math.max(v, a.weight), 1);
    for (const link of picture.arcs) {
      const a = end(link.from),
        b = end(link.to);
      if (!a || !b) continue;
      const middle = a.clone().lerp(b, 0.5);
      middle.y = Math.max(a.y, b.y) + 3 + a.distanceTo(b) * 0.24;
      const radius = picture.selected
        ? 0.1 + 0.3 * Math.sqrt(link.weight / max)
        : 0.12 + (0.2 * link.weight) / max;
      const tone =
        link.kind === 'uses' ? 'chart-primary' : link.kind === 'used' ? 'chart-watch' : 'accent';
      const curve = new QuadraticBezierCurve3(a, middle, b);
      arcs.add(
        new Mesh(
          new TubeGeometry(curve, 40, radius, 8),
          new MeshBasicMaterial({ color: css(tone), transparent: true, opacity: 0.9 }),
        ),
      );
    }
  }
  function paint() {
    const css = palette(host);
    const dark = css('bg-editor').getHSL({ h: 0, s: 0, l: 0 }).l < 0.5;
    scene.background = css('bg-editor');
    scene.fog = new Fog(scene.background, 420, 900);
    ground.material.color.copy(scene.background);
    sun.intensity = dark ? 2.2 : 2.35;
    fill.intensity = dark ? 0.7 : 0.45;
    sky.intensity = dark ? 1.25 : 1.08;
    outline.material.color.copy(css('fg-strong'));
    plates.material.color.copy(css('city-district'));
    blocks.material.color.copy(css('city-block'));
    const paints = new Map<string, Color>();
    picture.buildings.forEach((b, i) => {
      const lot = plan.lots[i];
      const h = (heights[i] = picture.flat ? 0.04 : b.height + 0.04);
      buildings.setMatrixAt(i, matrix.makeScale(lot.w, h, lot.d).setPosition(lot.x, 0, lot.z));
      if (!paints.has(b.tone)) paints.set(b.tone, css('city-' + b.tone));
      buildings.setColorAt(i, colour.copy(paints.get(b.tone)!));
    });
    buildings.instanceMatrix.needsUpdate = true;
    if (buildings.instanceColor) buildings.instanceColor.needsUpdate = true;
    buildings.computeBoundingSphere();
    renderer.shadowMap.needsUpdate = true;
    mark();
    drawLinks(css);
    invalidate();
  }
  function move(fly: boolean) {
    const index = fly ? indexes.get(picture.selected ?? '') : undefined;
    const dest = frameCity(
      camera,
      picture.flat,
      index == null ? undefined : plan.lots[index],
      index == null ? 0 : heights[index],
    );
    const start = performance.now(),
      eye = camera.position.clone(),
      target = controls.target.clone();
    animation = (now) => {
      const t = motion.matches ? 1 : Math.min(1, Math.max(0, (now - start) / 620));
      const eased = 1 - (1 - t) ** 3;
      camera.position.lerpVectors(eye, dest.eye, eased);
      controls.target.lerpVectors(target, dest.target, eased);
      return t < 1;
    };
    invalidate();
  }
  function resize() {
    if (!host.clientWidth || !host.clientHeight) return;
    renderer.setSize(host.clientWidth, host.clientHeight, false);
    camera.aspect = host.clientWidth / host.clientHeight;
    camera.updateProjectionMatrix();
    animation = undefined;
    const dest = frameCity(camera, picture.flat);
    camera.position.copy(dest.eye);
    controls.target.copy(dest.target);
    controls.update();
    if (picture.selected) move(true);
    invalidate();
  }
  function update(next: Picture) {
    const refocus = next.selected !== picture.selected || next.flat !== picture.flat;
    picture = next;
    paint();
    tags.update(plan, picture);
    if (refocus) move(true);
  }
  const stop = picking(
    canvas,
    camera,
    buildings,
    (i, x, y) => {
      if (highlight !== i) {
        highlight = i;
        mark();
        invalidate();
      }
      const b = picture.buildings[i];
      const box = host.getBoundingClientRect();
      hover(
        b ? b.file.path + ' · ' + b.file.feature + ' · ' + b.reason : '',
        x - box.left,
        y - box.top,
      );
    },
    (i) => {
      if (i >= 0) select(picture.buildings[i].file.path);
    },
  );
  const size = new ResizeObserver(resize),
    theme = new MutationObserver(paint);
  size.observe(host);
  theme.observe(document.documentElement, {
    attributes: true,
    attributeFilter: ['data-studio-theme'],
  });
  paint();
  tags.update(plan, picture);
  resize();
  return {
    update,
    home: () => move(false),
    dispose() {
      cancelAnimationFrame(frame);
      size.disconnect();
      theme.disconnect();
      stop();
      controls.dispose();
      sun.shadow.dispose();
      clear(scene);
      renderer.dispose();
      renderer.forceContextLoss();
      canvas.remove();
      labels.replaceChildren();
    },
  };
}
