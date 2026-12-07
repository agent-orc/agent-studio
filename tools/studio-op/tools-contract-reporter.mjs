export default async function* (events) {
  for await (const { type, data } of events) {
    if (type === 'test:summary') {
      const { file, success, counts } = data;
      yield JSON.stringify({ type, file, success, counts }) + '\n';
    } else if (type === 'test:pass' || type === 'test:fail') {
      const { file, name, skip, todo } = data;
      if (data.details?.type === 'test')
        yield JSON.stringify({ type, file, name, passed: type === 'test:pass' && !skip && !todo, skip }) + '\n';
    }
  }
}
