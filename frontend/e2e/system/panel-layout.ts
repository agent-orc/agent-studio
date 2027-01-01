export interface Measurement {
  left: number | null;
  findings: string[];
}

// Runs inside Chromium via locator.evaluate. Inspect the painted surfaces so a
// new component needs neither a test id nor a particular panel class.
export function measurePanels(root: Element, fullSurface = false): Measurement {
  const box = (el: Element) => el.getBoundingClientRect();
  const shown = (el: Element) => el.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })
    && box(el).width > 0 && box(el).height > 0;

  const transparent = 'rgba(0, 0, 0, 0)';
  let canvas = transparent;
  for (let node: Element | null = root; node && canvas === transparent; node = node.parentElement) {
    canvas = getComputedStyle(node).backgroundColor;
  }
  const tolerance = 1;
  const findings: string[] = [];
  const content = [
    'table,ul,ol,dl,[role="table"],[role="grid"],[role="list"]',
    'canvas,[role="img"]:not(img,video),svg[aria-label],[role="graphics-document"],[data-chart]',
  ].join(',');
  const controls = 'button,input,select,textarea,a[href],[role="button"],[role="combobox"],[role="switch"],[role="slider"]';
  const pictures = 'img,video,svg:has(image),[role="img"][style*="background-image"]';
  const describe = (el: Element) => {
    const id = el.getAttribute('data-testid') || el.id || el.getAttribute('aria-label');
    if (id) return el.localName + '#' + id;
    const label = el.localName + (el.classList.length ? '.' + el.classList[0] : '');
    const heading = el.previousElementSibling;
    if (heading?.matches('h2,h3,h4')) return label + ' under ' + heading.textContent?.trim();
    const region = el.parentElement?.closest('[data-testid],[aria-labelledby]');
    const context = region?.getAttribute('data-testid') ?? region?.getAttribute('aria-labelledby');
    return context ? label + ' in ' + context : label;
  };

  function panelOf(el: Element): Element | null {
    for (let node = el.parentElement; node && node !== root; node = node.parentElement) {
      const css = getComputedStyle(node);
      if (css.display === 'contents' || node.matches('tr,td,th,li,button,a')) continue;
      if (node.matches('main,[role="main"]')) continue;
      if (css.backgroundColor !== transparent && css.backgroundColor !== canvas) return node;
    }
    return null;
  }

  // Compare only edges the user can see. Scrollable rows and tables may
  // extend the content box without painting outside the containing surface.
  function escapes(el: Element, panel: Element): boolean {
    let { left, right, top, bottom } = box(el);
    const bounds = box(panel);
    for (let node = el.parentElement; node; node = node.parentElement) {
      const css = getComputedStyle(node);
      const rect = box(node);
      if (css.overflowX !== 'visible') {
        left = Math.max(left, rect.left);
        right = Math.min(right, rect.right);
      }
      if (css.overflowY !== 'visible') {
        top = Math.max(top, rect.top);
        bottom = Math.min(bottom, rect.bottom);
      }
      if (node === panel) break;
    }
    return right > left && bottom > top && (left < bounds.left - tolerance || right > bounds.right + tolerance ||
      top < bounds.top - tolerance || bottom > bounds.bottom + tolerance);
  }

  const edges: number[] = [];
  for (const el of root.querySelectorAll([content, controls, pictures].join(','))) {
    if (!shown(el) || el.closest('nav,[role="tablist"],[role="menu"],[role="listbox"],[role="dialog"]')) continue;
    const panel = panelOf(el);
    if (el.matches(content)) edges.push(box(panel ?? el).left);
    if (!panel) {
      if (!fullSurface && el.matches(content)) findings.push('on canvas ' + describe(el));
      continue;
    }

    if (!el.matches(controls + ',' + pictures)) continue;
    const bounds = box(panel);
    const rect = box(el);
    const name = describe(el) + ' in ' + describe(panel);
    if (escapes(el, panel)) {
      findings.push('outside panel ' + name);
    }
    if (el.matches(pictures) && (panel as HTMLElement).innerText?.trim() &&
        rect.width * rect.height > 0.4 * bounds.width * bounds.height) {
      findings.push('picture over 40% ' + name);
    }
  }

  // A page can have columns. Measure the outermost content, relative to the
  // editor so the sidebar and the phone drawer do not affect the comparison.
  // A fixed page heading must not hide an inset table, list or chart.
  if (!edges.length) {
    for (const el of root.querySelectorAll('h1,h2')) {
      if (shown(el)) edges.push(box(panelOf(el) ?? el).left);
    }
  }
  if (!edges.length) {
    const header = Array.from(root.querySelectorAll('header')).find(shown);
    if (header) edges.push(box(panelOf(header) ?? header).left);
  }
  return { left: fullSurface || !edges.length ? null : Math.round(Math.min(...edges) - box(root).left), findings };
}

export interface Scan extends Measurement {
  page: string;
  area: string;
  width: number;
}

export function report(scans: Scan[], baseline: Record<string, string[]>) {
  const counts: Record<string, number> = {};
  const known: string[] = [];
  const added: string[] = [];
  const remaining = new Map(Object.entries(baseline).map(([key, entries]) => [key, [...entries]]));
  for (const scan of scans) {
    const key = scan.area + '/' + scan.page + '@' + scan.width;
    const entries = remaining.get(key) ?? [];
    counts[key] = 0;
    function record(kind: string, detail = kind) {
      counts[key]++;
      const index = entries.indexOf(kind);
      const line = 'DR-29 ' + key + ' ' + detail;
      if (index < 0) added.push(line);
      else {
        known.push(line);
        entries.splice(index, 1);
      }
    }

    for (const finding of scan.findings) record(finding);
    if (scan.left !== null) {
      const reference = scans.find(other => other.area === scan.area && other.width === scan.width && other.left !== null);
      if (reference?.left != null && Math.abs(scan.left - reference.left) > 1) {
        record('left edge', 'left edge ' + scan.left + 'px differs from ' + reference.page + ' ' + reference.left + 'px');
      }
    }
  }
  const stale = Array.from(remaining).flatMap(([key, entries]) =>
    entries.map(entry => 'DR-29 ' + key + ' ' + entry));
  return { counts, known, added, stale };
}
