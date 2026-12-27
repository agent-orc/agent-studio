// Markdown cells of the production configuration inventory. A long list changes
// with every new reader of a setting, so it is replaced by a fixed text.
export const maxSources = 12;
export const maxFallbacks = 6;

function markdownCell(value) {
  return value.replace(/\s+/g, ' ').replaceAll('|', '&#124;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');
}

export function code(value) {
  return `<code>${markdownCell(value.replaceAll('&', '&amp;'))}</code>`;
}

function confidential(key) {
  return /(?:key|token|password|secret|credential|bootstrapcode)(?:value)?$/i.test(key.replaceAll('_', '').replaceAll('-', ''))
    && !/(?:public|fingerprint|url|mode|name|enabled|target)/i.test(key);
}

export function valueCell(key, value) {
  if (confidential(key) && value && !['unset', '""', '[]'].includes(value) && !value.startsWith('<')) {
    return 'Configured (value omitted)';
  }
  return code(value);
}

export function defaultCell(key, defaults, sources) {
  if (defaults.size > maxFallbacks) return 'Differs by caller';
  if (defaults.size) return [...defaults].sort().map(value => valueCell(key, value)).join(' / ');
  return sources.size ? 'section' : 'unset';
}

export function sourceCell(sources) {
  if (sources.size > maxSources) return 'Read in many places';
  return [...sources].sort().map(source => `[${source.split('/').at(-1)}](../../${source})`).join(', ')
    || 'Deployment files above';
}
