import { PerspectiveCamera, Vector3 } from 'three';
import type { Lot } from '../layout';
export function frameCity(camera: PerspectiveCamera, flat: boolean, lot?: Lot, height = 0) {
  const dir = flat ? new Vector3(0, 1, 0.0001) : new Vector3(-0.17, 0.7, 0.69);
  if (lot) {
    const target = new Vector3(lot.x, 0, lot.z);
    return {
      target,
      eye: target.clone().add(flat ? new Vector3(0, 46, 0.01) : new Vector3(-24, 40 + height, 58)),
    };
  }
  const target = new Vector3(0, flat ? 0 : 1, 0),
    probe = new PerspectiveCamera(camera.fov, camera.aspect, 1, 1100);
  const corners: Vector3[] = [];
  for (const x of [-60, 60])
    for (const z of [-120 / 2.9, 120 / 2.9])
      for (const y of [0, flat ? 0 : 5]) corners.push(new Vector3(x, y, z));
  const v = new Vector3();
  for (let distance = 40; distance < 460; distance += 3) {
    probe.position.copy(target).addScaledVector(dir, distance);
    probe.lookAt(target);
    probe.updateMatrixWorld();
    if (
      corners.every((p) => {
        v.copy(p).project(probe);
        return Math.abs(v.x) < 0.97 && v.y < (flat ? 0.84 : 0.9) && v.y > -0.93;
      })
    )
      break;
  }
  return { target, eye: probe.position };
}
