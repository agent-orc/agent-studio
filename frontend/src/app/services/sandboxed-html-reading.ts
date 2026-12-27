/**
 * AGT-5396: the reading mode of an isolated HTML frame, used by the phone
 * reader. It sets one text size and one page margin, lets tables and wide
 * pictures scroll inside themselves, and tells the host how far the person has
 * read. The frame keeps its sandbox and its policy; host and frame exchange
 * messages only.
 */

/** Frame to host: the reading script runs and waits for {@link ISOLATED_HTML_READING_SET_MESSAGE}. */
export const ISOLATED_HTML_READING_READY_MESSAGE = 'agent-studio:isolated-html-reading-ready';
/** Host to frame: `{ size, position, anchor }`; a message without `position` changes the text size only. */
export const ISOLATED_HTML_READING_SET_MESSAGE = 'agent-studio:isolated-html-reading-set';
/** Frame to host: `{ progress }` from 0 to 1. */
export const ISOLATED_HTML_READING_PROGRESS_MESSAGE = 'agent-studio:isolated-html-reading-progress';

export interface DocumentHeading {
  /** Element id inside the frame. */
  readonly id: string;
  /** Position among all headings of the page; it names a heading of a rendered Markdown page. */
  readonly index: number;
  readonly level: number;
  readonly text: string;
}

export const READING_HEADINGS = 'h1, h2, h3';

/**
 * The first three heading levels in document order. A heading without an id
 * gets one, so the host's list and the frame, which both run this over the same
 * page, name the same element.
 */
export function identifyHeadings(root: ParentNode): DocumentHeading[] {
  return Array.from(root.querySelectorAll<HTMLElement>(READING_HEADINGS)).flatMap((element, index) => {
    if (!element.id) element.id = `studio-heading-${index}`;
    const text = (element.textContent ?? '').replace(/\s+/g, ' ').trim();
    return text ? [{ id: element.id, index, level: Number(element.tagName[1]), text }] : [];
  });
}

const SCROLL_BOX = 'data-studio-reading-scroll';

export const ISOLATED_HTML_READING_CSS = `
  html { -webkit-text-size-adjust: 100% !important; text-size-adjust: 100% !important; scroll-padding-top: 16px; }
  body { box-sizing: border-box !important; width: auto !important; min-width: 0 !important; max-width: none !important;
    margin: 0 !important; padding: 16px !important; font-size: var(--reading-text-size, 17px) !important;
    line-height: 1.6 !important; overflow-wrap: anywhere; }
  body > main, body > article, body > main > article, body > div:only-of-type {
    margin: 0 !important; padding: 0 !important; }
  body > :first-child, body > :is(main, article, div:only-of-type) > :first-child { margin-top: 0 !important; }
  body :where(main, article, section, div, header, footer, aside, figure, ul, ol, dl) {
    box-sizing: border-box; min-width: 0 !important; max-width: 100% !important; }
  body :is(p, li, dd, dt, blockquote) { font-size: var(--reading-text-size, 17px) !important; line-height: 1.6 !important; }
  body :is(td, th, pre, figcaption) { font-size: calc(var(--reading-text-size, 17px) * .875) !important; }
  h1 { font-size: calc(var(--reading-text-size, 17px) * 1.5) !important; line-height: 1.2 !important; }
  h2 { font-size: calc(var(--reading-text-size, 17px) * 1.25) !important; line-height: 1.3 !important; }
  h3 { font-size: calc(var(--reading-text-size, 17px) * 1.1) !important; line-height: 1.35 !important; }
  img, svg, video, canvas { max-width: 100%; }
  img, video { height: auto; }
  pre { max-width: 100% !important; overflow-x: auto !important; }
  [${SCROLL_BOX}] { max-width: 100% !important; overflow-x: auto !important; overscroll-behavior-x: contain; }
  [${SCROLL_BOX}] > table { max-width: none !important; }
  [${SCROLL_BOX}] :is(td, th) { min-width: 9em; overflow-wrap: normal; word-break: normal; }
  [${SCROLL_BOX}] > :is(img, picture, svg) { max-width: none !important; }
  [${SCROLL_BOX}] > picture > img { width: 100% !important; max-width: none !important; }
  [data-decision-id] :is(ul, ol):has([data-studio-decision-option]) { padding-inline-start: 0 !important; }
  [data-studio-decision-option] { min-height: 48px !important; }`;

/** Runs inside the frame; it must not reference anything outside its own text. */
export function isolatedHtmlReadingScript(): string {
  return `(function(){
var root=document.documentElement,position=null,anchor=null,moved=false,started=false,timer=0,own=0;
function room(){return root.clientWidth-32;}
function box(el){
var parent=el.parentElement;
if(!parent||(el.closest&&el.closest('[${SCROLL_BOX}]')))return false;
var holder=document.createElement('div');
holder.setAttribute('${SCROLL_BOX}','');
parent.insertBefore(holder,el);
holder.appendChild(el);
return true;
}
// A picture that fills the column but is much wider keeps a readable width and scrolls in its box.
function widen(el,natural){
var shown=el.getBoundingClientRect().width;
if(!(natural>room()*1.25)||shown<room()*.6||getComputedStyle(el).position!=='static')return;
var outer=el.parentElement&&el.parentElement.tagName==='PICTURE'?el.parentElement:el;
if(!box(outer))return;
if(outer!==el)outer.style.display='block';
outer.style.setProperty('width',Math.min(natural,960)+'px','important');
}
function fit(){
Array.prototype.forEach.call(document.querySelectorAll('table'),function(table){
if(!table.parentElement.closest('table'))box(table);
});
Array.prototype.forEach.call(document.images,function(image){if(image.complete)widen(image,image.naturalWidth);});
Array.prototype.forEach.call(document.querySelectorAll('svg[viewBox]'),function(svg){
if(!svg.parentElement.closest('svg'))widen(svg,svg.viewBox.baseVal.width);
});
// Authored columns that do not fit stand below each other.
Array.prototype.forEach.call(document.body.querySelectorAll('*'),function(el){
if(el.scrollWidth<=el.clientWidth+1||el.closest('[${SCROLL_BOX}],pre,svg'))return;
var style=getComputedStyle(el);
if(/grid$/.test(style.display))el.style.setProperty('grid-template-columns','minmax(0,1fr)','important');
else if(/flex$/.test(style.display)&&style.flexDirection.indexOf('row')===0)el.style.setProperty('flex-wrap','wrap','important');
});
if(typeof studioFocusScrollRegions==='function')studioFocusScrollRegions(document);
}
function range(){return root.scrollHeight-window.innerHeight;}
function progress(){var max=range();return max<=1?1:Math.max(0,Math.min(1,window.scrollY/max));}
function go(value){window.scrollTo({top:value*Math.max(0,range()),behavior:'instant'});}
function report(){
if(!started||timer)return;
timer=setTimeout(function(){
timer=0;
parent.postMessage({type:'${ISOLATED_HTML_READING_PROGRESS_MESSAGE}',progress:progress()},'*');
},120);
}
// Pictures arrive late and move the text; the place is kept until the person scrolls.
function hold(on){moved=!on;root.style.overflowAnchor=on?'none':'';}
function place(){
if(!started||moved)return;
var target=anchor&&document.getElementById(anchor);
if(target)target.scrollIntoView({block:'start',behavior:'instant'});
else if(position!==null)go(position);
own=window.scrollY;
}
['touchstart','wheel','keydown','pointerdown'].forEach(function(type){
window.addEventListener(type,function(){hold(false);},{passive:true,capture:true});
});
// A screen reader scrolls without a touch, a wheel or a key.
window.addEventListener('scroll',function(){
if(started&&!moved&&Math.abs(window.scrollY-own)>2)hold(false);
report();
},{passive:true});
window.addEventListener('resize',function(){fit();place();report();});
document.addEventListener('load',function(event){
if(event.target&&event.target.tagName==='IMG'){fit();place();report();}
},true);
window.addEventListener('message',function(event){
if(event.source!==parent)return;
var message=event.data;
if(!message||message.type!=='${ISOLATED_HTML_READING_SET_MESSAGE}')return;
var before=progress();
if(typeof message.size==='string'&&/^\\d{1,2}(\\.\\d+)?px$/.test(message.size))root.style.setProperty('--reading-text-size',message.size);
if(typeof message.position==='number'){
position=message.position;
anchor=typeof message.anchor==='string'?message.anchor:null;
hold(true);
started=true;
fit();
place();
}else{fit();go(before);own=window.scrollY;}
report();
});
fit();
if(typeof ResizeObserver==='function')new ResizeObserver(function(){place();report();}).observe(document.body);
parent.postMessage({type:'${ISOLATED_HTML_READING_READY_MESSAGE}'},'*');
})();`;
}
