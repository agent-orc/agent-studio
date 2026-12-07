export interface Bad {
  a(): void;
  b(): void;
  a(x: number): void;
}
export interface Good {
  a(): void;
  a(x: number): void;
  b(): void;
}
