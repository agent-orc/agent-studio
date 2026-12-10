export function run(): number {
  try {
    return 1;
  } finally {
    return 2;
  }
}
export function ok(): number {
  try {
    return 1;
  } finally {
    console.log('done');
  }
}
