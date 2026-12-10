export class Bad {
  get name(): string {
    return 'bad';
  }
}
export class Good {
  readonly name = 'good';
}
