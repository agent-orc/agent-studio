import { Vector3, type Camera } from 'three';
import type { Layout } from '../layout';
import { nameOf } from '../questions';
import type { Picture } from '../model';

interface Label {
  el: HTMLElement;
  position: Vector3;
  index?: number;
  width: number;
  height: number;
}
export class Tags {
  private labels: Label[] = [];
  constructor(private readonly host: HTMLElement) {}
  update(layout: Layout, picture: Picture) {
    const add = (name: string, position: Vector3, index?: number) => {
      const el = document.createElement('span');
      el.textContent = name;
      el.className = index == null ? 'district' : 'answer';
      this.host.append(el);
      this.labels.push({ el, position, index, width: 0, height: 0 });
    };
    this.labels = [];
    this.host.replaceChildren();
    for (const path of picture.tags) {
      const i = picture.buildings.findIndex((b) => b.file.path === path);
      if (i < 0) continue;
      const lot = layout.lots[i];
      add(nameOf(picture.buildings[i].file), new Vector3(lot.x, 0, lot.z), i);
    }
    for (const d of [...layout.districts].sort((a, b) => b.weight - a.weight).slice(0, 14)) {
      add(d.key.slice(d.key.indexOf('/') + 1), new Vector3(d.x + d.w / 2, 0, d.z + d.d * 0.86));
    }
    for (const tag of this.labels) {
      tag.width = tag.el.offsetWidth;
      tag.height = tag.el.offsetHeight;
    }
  }
  place(camera: Camera, heights: Float32Array) {
    const width = this.host.clientWidth,
      height = this.host.clientHeight;
    const used: DOMRect[] = [];
    for (const tag of this.labels) {
      const point = tag.position.clone();
      if (tag.index != null) point.y = heights[tag.index];
      point.project(camera);
      const x = ((point.x + 1) * width) / 2 - tag.width / 2,
        y = ((1 - point.y) * height) / 2 - tag.height / 2 - (tag.index == null ? 0 : 16);
      // Give the seven answers first choice of space, then fit the quieter district labels.
      const box = new DOMRect(x, y, tag.width, tag.height);
      const inside = point.z < 1 && point.z > -1 && box.left > 4 && box.right < width - 4;
      const free = () =>
        box.top > 4 &&
        box.bottom < height - 4 &&
        !used.some(
          (b) =>
            box.left < b.right + 3 &&
            box.right > b.left - 3 &&
            box.top < b.bottom + 3 &&
            box.bottom > b.top - 3,
        );
      if (inside && tag.index != null && !free()) {
        for (const offset of [1, -1, 2, -2]) {
          box.y = y + offset * (tag.height + 4);
          if (free()) break;
        }
      }
      tag.el.hidden = !inside || !free();
      if (!tag.el.hidden) {
        tag.el.style.transform = 'translate(' + x + 'px,' + box.y + 'px)';
        used.push(box);
      }
    }
  }
}
