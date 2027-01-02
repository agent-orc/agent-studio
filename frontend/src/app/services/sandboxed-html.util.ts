import type { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { ISOLATED_HTML_READING_CSS, identifyHeadings, isolatedHtmlReadingScript } from './sandboxed-html-reading';
import { isWorkAppHtml } from './work-app-reference';

/**
 * `extraImgOrigin` lets the host's own origin serve `img-src` requests, so
 * artifact `<img>` references rewritten to the wiki assets API (see
 * `resolveAssetSrc` on `buildIsolatedHtmlSrcdoc`) can actually load; the
 * sandboxed iframe has an opaque origin, so `'self'` would not match it.
 */
export function buildIsolatedHtmlCsp(extraImgOrigin?: string): string {
  const imgSrc = extraImgOrigin ? `data: ${extraImgOrigin}` : 'data:';
  return "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; " +
    `img-src ${imgSrc}; font-src data:; connect-src 'none'; media-src data:; ` +
    "object-src 'none'; frame-src 'none'; child-src 'none'; worker-src 'none'; " +
    "form-action 'none'; base-uri 'none'";
}

export const ISOLATED_HTML_LINK_MESSAGE = 'agent-studio:isolated-html-link';
export const ISOLATED_HTML_ANCHORS_READY_MESSAGE = 'agent-studio:isolated-html-anchors-ready';
export const ISOLATED_HTML_ACTIVE_ANCHOR_MESSAGE = 'agent-studio:isolated-html-active-anchor';
export const ISOLATED_HTML_SCROLL_ANCHOR_MESSAGE = 'agent-studio:isolated-html-scroll-anchor';
export const ISOLATED_HTML_TRACK_ANCHORS_MESSAGE = 'agent-studio:isolated-html-track-anchors';
export const WORKBENCH_DECISION_READY_MESSAGE = 'agent-studio:workbench-decision-ready';
export const WORKBENCH_DECISION_CHANGE_MESSAGE = 'agent-studio:workbench-decision-change';
export const WORKBENCH_DECISION_HYDRATE_MESSAGE = 'agent-studio:workbench-decision-hydrate';
export const WORKBENCH_DECISION_FOCUS_ACTION_MESSAGE = 'agent-studio:workbench-decision-focus-action';
/** Host to frame: scroll one inline decision point into view and mark it (UI-1 decision rail). */
export const WORKBENCH_DECISION_REVEAL_MESSAGE = 'agent-studio:workbench-decision-reveal';
/** Frame to host: the element the person Alt+clicked, for a click comment on a chat artifact (AGT-5168). */
export const ISOLATED_HTML_ELEMENT_REF_MESSAGE = 'agent-studio:isolated-html-element-ref';

/** An element reference posted by the frame: its `data-ref`, a short CSS path and a visible label. */
export interface IsolatedHtmlElementRef {
  dataRef?: string;
  selector?: string;
  label: string;
}

export type IsolatedHtmlNavigation =
  | { kind: 'wiki'; relPath: string }
  | { kind: 'external'; url: string };

/**
 * Wrap repository-authored HTML behind a policy-first document. DOMParser is
 * inert, so artifact scripts do not execute until the fixed wrapper reaches an
 * iframe with `sandbox="allow-scripts"`. The missing `allow-same-origin`
 * capability keeps the resulting document on an opaque origin.
 */
/**
 * Give every scrolling element without focusable content a tab stop, and take
 * it back once the element no longer scrolls. Runs inside the isolated frame,
 * so it must not reference anything outside its own body.
 */
export function focusScrollRegions(doc: Document): void {
  const marker = 'data-studio-scroll-focus';
  for (const el of Array.from(doc.body.querySelectorAll<HTMLElement>('*'))) {
    const style = doc.defaultView!.getComputedStyle(el);
    const scrollable = /auto|scroll/.test(style.overflowX + ' ' + style.overflowY)
      && (el.scrollWidth > el.clientWidth + 1 || el.scrollHeight > el.clientHeight + 1);
    const hasFocusable = !!el.querySelector('a[href], button, input, select, textarea, [tabindex]');
    if (scrollable && !hasFocusable && !el.hasAttribute('tabindex')) {
      el.setAttribute('tabindex', '0');
      el.setAttribute(marker, '');
    } else if (!scrollable && el.hasAttribute(marker)) {
      el.removeAttribute('tabindex');
      el.removeAttribute(marker);
    }
  }
}

export function buildIsolatedHtmlSrcdoc(
  html: string,
  options: {
    workbenchDecisions?: boolean;
    documentPattern?: 'ui' | 'concept';
    colorScheme?: 'light' | 'dark';
    /**
     * Rewrites an artifact-authored `<img src>` (relative to the dossier/wiki
     * doc's own folder, e.g. `assets/foo.png`) to a loadable URL, typically
     * the wiki assets API via `resolveWikiImageSrc`. Without this, sibling
     * assets 404 because the frame's base is forced to `about:blank`.
     */
    resolveAssetSrc?: (src: string) => string;
    /**
     * Repository path of the document. A work app (AGT-5177) names it in the
     * references it copies; the frame itself only sees `about:srcdoc`.
     */
    workAppPath?: string;
    /**
     * Post an {@link ISOLATED_HTML_ELEMENT_REF_MESSAGE} when the person
     * Alt+clicks an element, instead of following the click (AGT-5168).
     */
    elementReferences?: boolean;
    /** Reading mode of the phone reader (AGT-5396), see `sandboxed-html-reading.ts`. */
    reading?: boolean;
  } = {},
): string {
  if (!html) return '';
  const parser = new DOMParser();
  const artifact = parser.parseFromString(html, 'text/html');
  const wrapper = parser.parseFromString(
    '<!doctype html><html><head></head><body></body></html>',
    'text/html',
  );

  for (const control of Array.from(artifact.querySelectorAll('base, meta'))) {
    if (isArtifactSecurityControl(control)) control.remove();
  }

  const origin = typeof window !== 'undefined' ? window.location.origin : '';
  let permitOriginImages = false;
  if (options.resolveAssetSrc) {
    const resolveAssetSrc = options.resolveAssetSrc;
    for (const image of Array.from(artifact.querySelectorAll('img[src]'))) {
      const src = image.getAttribute('src');
      if (!src) continue;
      const resolved = absolutizeAssetUrl(resolveAssetSrc(src), origin);
      if (resolved !== src) permitOriginImages = true;
      image.setAttribute('src', resolved);
    }
  }

  const policy = wrapper.createElement('meta');
  policy.httpEquiv = 'Content-Security-Policy';
  policy.content = buildIsolatedHtmlCsp(permitOriginImages ? origin : undefined);
  const base = wrapper.createElement('base');
  base.href = 'about:blank';
  wrapper.head.append(policy, base);

  copyAttributes(artifact.documentElement, wrapper.documentElement);
  // The descriptor is authoritative for the article variant. Existing HTML
  // without v2 template selectors is unaffected by this neutral data hook.
  wrapper.documentElement.setAttribute(
    'data-document-pattern', options.documentPattern === 'ui' ? 'ui' : 'concept');
  if (options.workAppPath && isWorkAppHtml(html))
    wrapper.documentElement.setAttribute('data-work-app-path', options.workAppPath);
  else wrapper.documentElement.removeAttribute('data-work-app-path');
  copyAttributes(artifact.head, wrapper.head);
  copyAttributes(artifact.body, wrapper.body);
  for (const node of Array.from(artifact.head.childNodes))
    wrapper.head.append(wrapper.importNode(node, true));
  for (const node of Array.from(artifact.body.childNodes))
    wrapper.body.append(wrapper.importNode(node, true));

  if (options.reading) {
    identifyHeadings(wrapper.body);
    const style = wrapper.createElement('style');
    style.textContent = ISOLATED_HTML_READING_CSS;
    wrapper.body.append(style);
  }

  if (options.colorScheme) {
    wrapper.documentElement.style.colorScheme = options.colorScheme;
    for (const style of Array.from(wrapper.querySelectorAll('style'))) {
      style.textContent = (style.textContent ?? '').replace(
        /prefers-color-scheme\s*:\s*(light|dark)/gi,
        (_match, scheme: string) => options.colorScheme === scheme.toLowerCase()
          ? 'min-width: 0' : 'min-width: 999999px',
      );
    }
  }

  // Registered before the link delegate, so an Alt+click on a link only
  // reports the element and never navigates.
  if (options.elementReferences) {
    const marker = wrapper.createElement('style');
    marker.textContent = '[data-studio-ref-target]{outline:2px solid AccentColor !important;'
      + 'outline-offset:2px !important;cursor:crosshair !important}';
    wrapper.head.append(marker);
    const references = wrapper.createElement('script');
    references.textContent = isolatedHtmlElementRefScript();
    wrapper.body.append(references);
  }

  // `base=about:blank` also disables in-page anchors. Restore scrolling inside
  // the frame and delegate every other link to the trusted host. The host
  // verifies the sending iframe and resolves the raw href against the current
  // repository path before it performs any navigation.
  const nav = wrapper.createElement('script');
  nav.textContent = `function studioNavigate(e) {
    var a = e.target && e.target.closest ? e.target.closest('a[href]') : null;
    if (!a) return;
    if (e.type === 'auxclick' && e.button !== 1) return;
    var href = a.getAttribute('href') || '';
    e.preventDefault();
    if (href.charAt(0) === '#') {
      var id = href.slice(1);
      try { id = decodeURIComponent(id); } catch (_) { return; }
      var el = document.getElementById(id);
      if (!el) {
        var named = document.querySelectorAll('a[name]');
        for (var i = 0; i < named.length; i += 1) {
          if (named[i].getAttribute('name') === id) { el = named[i]; break; }
        }
      }
      var reduceMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
      if (el) el.scrollIntoView({ behavior: reduceMotion ? 'auto' : 'smooth', block: 'start' });
      return;
    }
    parent.postMessage({ type: '${ISOLATED_HTML_LINK_MESSAGE}', href: href, button: e.button, ctrlKey: e.ctrlKey, metaKey: e.metaKey }, '*');
  }
  document.addEventListener('click', studioNavigate, true);
  document.addEventListener('auxclick', studioNavigate, true);`;
  wrapper.body.append(nav);

  const anchorBridge = wrapper.createElement('script');
  anchorBridge.textContent = isolatedHtmlAnchorBridgeScript();
  wrapper.body.append(anchorBridge);

  // Authored tables and code blocks scroll on narrow frames; a scroll region
  // must take keyboard focus (WCAG 2.1.1, AGT-3835).
  const scrollRegions = wrapper.createElement('script');
  scrollRegions.textContent = `var studioFocusScrollRegions = ${focusScrollRegions.toString()};
  studioFocusScrollRegions(document);
  window.addEventListener('resize', function () { studioFocusScrollRegions(document); });`;
  wrapper.body.append(scrollRegions);

  if (options.workbenchDecisions) {
    const style = wrapper.createElement('style');
    style.textContent = `
      [data-studio-decision-enhanced] [data-option-id] {
        list-style: none !important;
      }
      [data-studio-decision-option] {
        display: flex !important;
        align-items: flex-start !important;
        gap: .55em !important;
        box-sizing: border-box !important;
        min-width: 24px !important;
        min-height: 24px !important;
        padding: .2em 0 !important;
        cursor: pointer !important;
      }
      [data-studio-decision-text] {
        display: block !important;
        flex: 1 1 auto !important;
        min-width: 0 !important;
        overflow-wrap: anywhere !important;
      }
      [data-studio-decision-control] {
        flex: 0 0 auto !important;
        width: 1.15em !important;
        height: 1.15em !important;
        min-width: 1.15em !important;
        margin: .15em 0 0 !important;
        accent-color: AccentColor !important;
        cursor: pointer !important;
      }
      [data-studio-decision-comment] {
        display: block !important;
        width: 100% !important;
        min-height: 3.4em !important;
        box-sizing: border-box !important;
        margin-top: .65em !important;
        border: 1px solid color-mix(in srgb, currentColor 28%, transparent) !important;
        border-radius: .45em !important;
        background: Canvas !important;
        padding: .55em .65em !important;
        color: CanvasText !important;
        font: inherit !important;
        resize: vertical !important;
      }
      [data-studio-decision-revealed] {
        outline: 2px solid AccentColor !important;
        outline-offset: 6px !important;
        border-radius: .3em !important;
      }
      [data-studio-decision-control]:focus-visible,
      [data-studio-decision-comment]:focus-visible {
        outline: 2px solid AccentColor !important;
        outline-offset: 2px !important;
      }
      @media (prefers-reduced-motion: reduce) {
        [data-studio-decision-enhanced] * { scroll-behavior: auto !important; }
      }`;
    wrapper.head.append(style);
    const decisions = wrapper.createElement('script');
    decisions.textContent = workbenchDecisionBridgeScript();
    wrapper.body.append(decisions);
  }

  // Last, so it measures the page after the decision controls are in place.
  if (options.reading) {
    const reading = wrapper.createElement('script');
    reading.textContent = isolatedHtmlReadingScript();
    wrapper.body.append(reading);
  }

  return `<!doctype html>${wrapper.documentElement.outerHTML}`;
}

/**
 * Alt+click posts the clicked element's nearest `data-ref`, a CSS path of at
 * most four steps (it stops at an id) and a label from its accessible name or
 * text. Alt+hover outlines the element that a click would name.
 */
function isolatedHtmlElementRefScript(): string {
  return `(function(){
function clip(text,max){text=String(text||'').replace(/\\s+/g,' ').trim();return text.length>max?text.slice(0,max-1)+'\u2026':text;}
function element(target){return target&&target.nodeType===1?target:target&&target.parentElement;}
function cssPath(el){
var parts=[];
while(el&&el.nodeType===1&&el!==document.documentElement&&parts.length<4){
if(el.id&&/^[A-Za-z][A-Za-z0-9_-]{0,63}$/.test(el.id)){parts.unshift('#'+el.id);break;}
var tag=el.tagName.toLowerCase(),index=1,sibling=el;
while((sibling=sibling.previousElementSibling))if(sibling.tagName===el.tagName)index+=1;
parts.unshift(index>1?tag+':nth-of-type('+index+')':tag);
el=el.parentElement;
}
return parts.join(' > ');
}
var marked=null;
function mark(el){
if(marked===el)return;
if(marked)marked.removeAttribute('data-studio-ref-target');
marked=el;
if(el)el.setAttribute('data-studio-ref-target','');
}
document.addEventListener('mousemove',function(e){mark(e.altKey?element(e.target):null);},true);
document.addEventListener('keyup',function(e){if(e.key==='Alt')mark(null);},true);
window.addEventListener('blur',function(){mark(null);});
document.addEventListener('click',function(e){
if(!e.altKey||e.button!==0)return;
var el=element(e.target);
if(!el)return;
e.preventDefault();
e.stopImmediatePropagation();
var owner=el.closest('[data-ref]');
var dataRef=owner?clip(owner.getAttribute('data-ref'),120):'';
var label=clip(el.getAttribute('aria-label')||el.getAttribute('alt')||el.getAttribute('title')||el.textContent,120);
parent.postMessage({type:'${ISOLATED_HTML_ELEMENT_REF_MESSAGE}',dataRef:dataRef,selector:cssPath(el),label:label||dataRef||el.tagName.toLowerCase()},'*');
},true);
})();`;
}

/**
 * The element reference of an {@link ISOLATED_HTML_ELEMENT_REF_MESSAGE}, or
 * null for any other message. Strings are trimmed and capped; a reference
 * needs at least a label, `data-ref` or selector.
 */
export function readIsolatedHtmlElementRef(data: unknown): IsolatedHtmlElementRef | null {
  if (!data || typeof data !== 'object') return null;
  const message = data as { type?: unknown; dataRef?: unknown; selector?: unknown; label?: unknown };
  if (message.type !== ISOLATED_HTML_ELEMENT_REF_MESSAGE) return null;
  const dataRef = cappedText(message.dataRef);
  const selector = cappedText(message.selector);
  const label = cappedText(message.label) || dataRef || selector;
  if (!label) return null;
  return { label, ...(dataRef ? { dataRef } : {}), ...(selector ? { selector } : {}) };
}

function cappedText(value: unknown): string {
  return typeof value === 'string' ? value.replace(/\s+/g, ' ').trim().slice(0, 200) : '';
}

function isolatedHtmlAnchorBridgeScript(): string {
  return `(function(){
var tracked=[],pending=false;
function anchorFor(id){return document.getElementById(id);}
function inventory(){
var ids=[],seen=Object.create(null);
Array.prototype.forEach.call(document.querySelectorAll('[id]'),function(element){
var id=element.id;
if(!id||seen[id])return;
seen[id]=true;
ids.push(id);
});
return ids;
}
function publishInventory(){
parent.postMessage({type:'${ISOLATED_HTML_ANCHORS_READY_MESSAGE}',anchors:inventory()},'*');
}
function activeId(){
var active=null,edge=Math.max(32,Math.min(96,window.innerHeight*.16));
for(var i=0;i<tracked.length;i+=1){
var element=anchorFor(tracked[i]);
if(!element)continue;
if(element.getBoundingClientRect().top<=edge)active=tracked[i];
else if(!active)return tracked[i];
else break;
}
return active;
}
function publishActive(){
pending=false;
parent.postMessage({type:'${ISOLATED_HTML_ACTIVE_ANCHOR_MESSAGE}',id:activeId()},'*');
}
function scheduleActive(){
if(pending)return;
pending=true;
requestAnimationFrame(publishActive);
}
window.addEventListener('scroll',scheduleActive,{passive:true});
window.addEventListener('message',function(event){
if(event.source!==parent)return;
var message=event.data;
if(!message||typeof message.type!=='string')return;
if(message.type==='${ISOLATED_HTML_TRACK_ANCHORS_MESSAGE}'&&Array.isArray(message.ids)){
tracked=message.ids.filter(function(id,index,ids){
return typeof id==='string'&&id.length<=512&&ids.indexOf(id)===index;
});
scheduleActive();
return;
}
if(message.type!=='${ISOLATED_HTML_SCROLL_ANCHOR_MESSAGE}'||typeof message.id!=='string')return;
var target=anchorFor(message.id);
if(!target){publishInventory();return;}
var reduceMotion=window.matchMedia&&window.matchMedia('(prefers-reduced-motion: reduce)').matches;
var behavior=reduceMotion?'auto':'smooth';
target.scrollIntoView({behavior:behavior,block:'start'});
scheduleActive();
if(behavior==='smooth')setTimeout(function(){
if(Math.abs(target.getBoundingClientRect().top)>96)target.scrollIntoView({behavior:'auto',block:'start'});
scheduleActive();
},500);
});
publishInventory();
})();`;
}

function workbenchDecisionBridgeScript(): string {
  return `(function () {
    var safeId = /^[A-Za-z0-9_-]{1,80}$/;
    var kinds = { single: true, multi: true, confirm: true };
    var points = [];
    var seen = Object.create(null);
    // The whole option is the label of its control, so a tap on the option
    // text selects it, and the text flows as one block beside the control.
    function wrapOption(option, input) {
      var host = option.tagName === 'LABEL' ? option : null;
      var inner = input.parentNode && input.closest ? input.closest('label') : null;
      if (inner && inner !== option && option.contains(inner)) {
        while (inner.firstChild) inner.parentNode.insertBefore(inner.firstChild, inner);
        inner.remove();
      }
      var text = document.createElement('span');
      text.setAttribute('data-studio-decision-text', '');
      if (!host) host = document.createElement('label');
      var source = host === option ? host : option;
      while (source.firstChild) text.appendChild(source.firstChild);
      if (input.parentNode) input.remove();
      host.appendChild(input);
      host.appendChild(text);
      if (host !== option) option.appendChild(host);
      host.setAttribute('data-studio-decision-option', '');
    }
    // Each point is a named group, so assistive technology announces the
    // question when focus enters its options.
    function nameGroup(point, id, kind) {
      if (!point.hasAttribute('role')) point.setAttribute('role', kind === 'single' ? 'radiogroup' : 'group');
      if (point.hasAttribute('aria-labelledby') || point.hasAttribute('aria-label')) return;
      var question = point.querySelector('[data-decision-question]')
        || point.querySelector('legend,h1,h2,h3,h4,h5,h6');
      if (question && (question.textContent || '').trim()) {
        if (!question.id) question.id = 'studio-decision-question-' + id;
        point.setAttribute('aria-labelledby', question.id);
        return;
      }
      point.setAttribute('aria-label', (point.getAttribute('data-decision-label') || id).trim());
    }
    Array.prototype.forEach.call(document.querySelectorAll('[data-decision-id][data-decision-kind]'), function (point) {
      var id = (point.getAttribute('data-decision-id') || '').trim();
      var kind = (point.getAttribute('data-decision-kind') || '').trim();
      if (!safeId.test(id) || !kinds[kind] || seen[id]) return;
      var optionIds = Object.create(null);
      var options = [];
      Array.prototype.forEach.call(point.querySelectorAll('[data-option-id]'), function (option) {
        var optionId = (option.getAttribute('data-option-id') || '').trim();
        if (!safeId.test(optionId) || optionIds[optionId]) return;
        optionIds[optionId] = true;
        var input = option.querySelector('input[type="checkbox"],input[type="radio"]');
        if (!input) input = document.createElement('input');
        wrapOption(option, input);
        input.type = kind === 'single' ? 'radio' : 'checkbox';
        if (kind === 'single') input.name = 'studio-decision-' + id;
        input.value = optionId;
        input.setAttribute('data-studio-decision-control', '');
        input.setAttribute('aria-label', (option.getAttribute('data-option-label') || option.textContent || optionId).trim());
        options.push({ id: optionId, input: input });
      });
      if (!options.length) return;
      var marker = point.querySelector('[data-comment]');
      var comment = null;
      if (marker) {
        if (marker.matches('textarea,input[type="text"]')) comment = marker;
        else comment = marker.querySelector('textarea,input[type="text"]');
        if (!comment) {
          comment = document.createElement('textarea');
          marker.appendChild(comment);
        }
        var commentLabel = (marker.getAttribute('data-comment') || marker.getAttribute('aria-label')
          || marker.getAttribute('placeholder') || marker.textContent || 'Optional comment').trim();
        comment.setAttribute('aria-label', commentLabel);
        if (!comment.getAttribute('placeholder')) comment.setAttribute('placeholder', commentLabel);
        comment.setAttribute('data-studio-decision-comment', '');
      }
      nameGroup(point, id, kind);
      point.setAttribute('data-studio-decision-enhanced', '');
      seen[id] = true;
      points.push({ id: id, kind: kind, root: point, options: options, comment: comment });
    });

    var lastPoint = points.length ? points[points.length - 1] : null;

    document.addEventListener('keydown', function (event) {
      if (!lastPoint || event.key !== 'Tab' || event.shiftKey || event.altKey || event.ctrlKey || event.metaKey) return;
      var controls = lastPoint.options.map(function (option) { return option.input; });
      if (lastPoint.comment) controls.push(lastPoint.comment);
      if (controls.length && event.target === controls[controls.length - 1]) {
        event.preventDefault();
        parent.postMessage({ type: '${WORKBENCH_DECISION_FOCUS_ACTION_MESSAGE}' }, '*');
      }
    }, true);

    function read() {
      return points.map(function (point) {
        return {
          decisionId: point.id,
          kind: point.kind,
          selectedOptionIds: point.options.filter(function (option) { return option.input.checked; })
            .map(function (option) { return option.id; }),
          comment: point.comment && point.comment.value.trim() ? point.comment.value.trim().slice(0, 20000) : null
        };
      });
    }
    function publish(type) { parent.postMessage({ type: type, responses: read() }, '*'); }
    document.addEventListener('change', function (event) {
      if (event.target && event.target.hasAttribute && event.target.hasAttribute('data-studio-decision-control'))
        publish('${WORKBENCH_DECISION_CHANGE_MESSAGE}');
    }, true);
    document.addEventListener('input', function (event) {
      if (event.target && event.target.hasAttribute && event.target.hasAttribute('data-studio-decision-comment'))
        publish('${WORKBENCH_DECISION_CHANGE_MESSAGE}');
    }, true);
    var revealed = null;
    window.addEventListener('message', function (event) {
      var message = event.data;
      if (message && message.type === '${WORKBENCH_DECISION_REVEAL_MESSAGE}' && typeof message.decisionId === 'string') {
        var target = points.find(function (candidate) { return candidate.id === message.decisionId; });
        if (!target) return;
        if (revealed) revealed.removeAttribute('data-studio-decision-revealed');
        revealed = target.root;
        revealed.setAttribute('data-studio-decision-revealed', '');
        var reduce = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
        target.root.scrollIntoView({ behavior: reduce ? 'auto' : 'smooth', block: 'center' });
        return;
      }
      if (!message || message.type !== '${WORKBENCH_DECISION_HYDRATE_MESSAGE}' || !Array.isArray(message.responses)) return;
      message.responses.forEach(function (response) {
        var point = points.find(function (candidate) { return candidate.id === response.decisionId; });
        if (!point || response.kind !== point.kind || !Array.isArray(response.selectedOptionIds)) return;
        point.options.forEach(function (option) {
          option.input.checked = response.selectedOptionIds.indexOf(option.id) >= 0;
          option.input.disabled = !!message.readonly;
        });
        if (point.comment) {
          point.comment.value = typeof response.comment === 'string' ? response.comment.slice(0, 20000) : '';
          point.comment.disabled = !!message.readonly;
        }
      });
    });
    publish('${WORKBENCH_DECISION_READY_MESSAGE}');
  })();`;
}

/**
 * Resolve a link reported by an isolated HTML frame without granting that
 * frame browser-navigation capability. Only repository-relative paths that
 * remain under `docs/` may enter the Wiki; absolute HTTP(S) links are external.
 */
export function resolveIsolatedHtmlNavigation(
  entryPath: string,
  href: string,
): IsolatedHtmlNavigation | null {
  const target = href.trim();
  if (!target || target.startsWith('#')) return null;

  if (/^https?:\/\//i.test(target) || target.startsWith('//')) {
    try {
      const url = new URL(target, 'https://external.invalid/');
      return url.protocol === 'http:' || url.protocol === 'https:'
        ? { kind: 'external', url: url.href }
        : null;
    } catch {
      return null;
    }
  }
  if (/^[a-z][a-z0-9+.-]*:/i.test(target)) return null;

  const cleanEntryPath = entryPath.trim().replaceAll('\\', '/').replace(/^\/+/, '');
  if (!cleanEntryPath.startsWith('docs/')) return null;
  try {
    const resolved = new URL(target.replaceAll('\\', '/'), `https://repository.invalid/${cleanEntryPath}`);
    if (resolved.origin !== 'https://repository.invalid') return null;
    const decodedPath = decodeURIComponent(resolved.pathname).replace(/^\/+/, '');
    if (!decodedPath.startsWith('docs/')) return null;
    const relPath = decodedPath.slice('docs/'.length);
    return relPath ? { kind: 'wiki', relPath } : null;
  } catch {
    return null;
  }
}

/**
 * Open an external link reported by a Dossier or Wiki frame after the operator
 * confirms it in the shared dialog. The dialog names the target host as the
 * URL parser reads it (internationalized names appear in their ASCII form), so
 * the link text inside the frame never decides what the operator sees.
 * Resolves `true` when the page was opened.
 */
export async function openIsolatedHtmlExternalLink(
  dialog: Pick<ConfirmDialogService, 'confirm'>,
  url: string,
): Promise<boolean> {
  let target: URL;
  try {
    target = new URL(url);
  } catch {
    return false;
  }
  if (target.protocol !== 'http:' && target.protocol !== 'https:') return false;
  const confirmed = await dialog.confirm({
    title: `Open ${target.host}?`,
    message: `This link leaves Agent Studio and opens a page on ${target.host} in a new tab.`,
    detail: target.href,
    confirmLabel: 'Open page',
    kind: 'primary',
  });
  if (!confirmed) return false;
  window.open(target.href, '_blank', 'noopener,noreferrer');
  return true;
}

/**
 * The frame's forced `about:blank` base makes root-relative URLs (the wiki
 * assets API returns `/api/...`) resolve unpredictably. Qualifying them
 * against the host's own origin up front sidesteps that entirely; already
 * absolute or `data:` URLs pass through `new URL` unchanged.
 */
function absolutizeAssetUrl(src: string, origin: string): string {
  if (!origin) return src;
  try {
    return new URL(src, origin).href;
  } catch {
    return src;
  }
}

function copyAttributes(source: Element, target: Element): void {
  for (const attribute of Array.from(source.attributes))
    target.setAttribute(attribute.name, attribute.value);
}

function isArtifactSecurityControl(node: Node): boolean {
  if (!(node instanceof HTMLBaseElement || node instanceof HTMLMetaElement)) return false;
  if (node instanceof HTMLBaseElement) return true;
  const httpEquiv = node.httpEquiv.trim().toLowerCase();
  return httpEquiv === 'content-security-policy'
    || httpEquiv === 'content-security-policy-report-only'
    || httpEquiv === 'refresh';
}
