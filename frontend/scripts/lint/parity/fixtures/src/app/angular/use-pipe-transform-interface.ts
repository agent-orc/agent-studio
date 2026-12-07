import { Pipe, PipeTransform } from '@angular/core';
import * as core from '@angular/core';

@Pipe({ name: 'missing' })
export class MissingPipe {
  transform(value: string): string {
    return value;
  }
}

@Pipe({ name: 'declared' })
export class DeclaredPipe implements PipeTransform {
  transform(value: string): string {
    return value;
  }
}

@Pipe({ name: 'namespaced' })
export class NamespacedPipe implements core.PipeTransform {
  transform(value: string): string {
    return value;
  }
}
