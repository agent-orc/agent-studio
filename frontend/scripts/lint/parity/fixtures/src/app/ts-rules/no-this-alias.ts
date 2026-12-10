export class Bad {
  value = 1;
  run(): () => number {
    const self = this;
    return () => self.value;
  }
  ok(): () => number {
    const { value } = this;
    return () => value;
  }
}
