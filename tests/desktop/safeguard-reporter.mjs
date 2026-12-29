// Node 24 test reporter. Keep one terminal event per test, including suite failures.
// While running the complete suite CI also uses the normal spec reporter for people.
import { basename } from 'node:path';

export default async function* report(events) {
  for await (const { type, data } of events) {
    if (type === 'test:summary') {
      if (!data.file) yield JSON.stringify({ type, success: data.success, counts: data.counts }) + '\n';
    } else if (type === 'test:pass' || type === 'test:fail') {
      const { entryFile, file, testId, parentId, nesting, name, skip, todo, details } = data;
      const error = details.error;
      yield JSON.stringify({
        type, entry: entryFile && basename(entryFile), file: file && basename(file), testId, parentId, nesting,
        name, skip: Boolean(skip), todo: Boolean(todo), kind: details.type,
        failure: error?.failureType, code: error?.cause?.code,
        message: error?.message?.slice(0, 1000),
        stack: error?.cause?.stack?.split('\n').filter(line => line.includes('file://')).slice(0, 8),
      }) + '\n';
    } else if (type === 'test:stderr' || type === 'test:stdout') {
      process.stderr.write(data.message);
    }
  }
}
