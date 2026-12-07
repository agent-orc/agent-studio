export class Counter {
  #unused = 1;
  #count = 0;
  private unusedTs = 2;
  next(): number {
    return ++this.#count;
  }
}
