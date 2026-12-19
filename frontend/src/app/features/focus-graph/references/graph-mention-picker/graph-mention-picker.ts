import {
  ChangeDetectionStrategy, Component, Directive, ElementRef, Injector, OnDestroy, ViewContainerRef,
  afterNextRender, computed, effect, inject, input, output, signal, type ComponentRef,
} from '@angular/core';
import { Subscription, catchError, of, switchMap, timer } from 'rxjs';
import type { GraphNode } from '../../focus-graph.model';
import { FocusGraphService } from '../../focus-graph.service';
import { GraphMentionChipComponent } from '../graph-mention-chip/graph-mention-chip';
import { referenceKind } from '../graph-reference';
import { positionReferencePopover } from '../reference-popover-position';

interface Mention {
  project: string;
  node: GraphNode;
  markdown: string;
  title: string;
}

interface SearchRange {
  start: number;
  end: number;
  query: string;
}

const kinds = ['Plan', 'Decision document', 'Report', 'Guide', 'Story', 'Decision', 'Planned card', 'Goal', 'Document'];
let nextPicker = 0;

@Component({
  selector: 'app-graph-mention-picker',
  imports: [GraphMentionChipComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './graph-mention-picker.html',
  styleUrl: './graph-mention-picker.scss',
  host: { '[class.has-drafts]': 'mentions().length > 0' },
})
export class GraphMentionPickerComponent {
  readonly id = input.required<string>();
  readonly picked = output<GraphNode>();
  readonly query = signal<string | null>(null);
  readonly nodes = signal<readonly GraphNode[]>([]);
  readonly loading = signal(false);
  readonly failed = signal(false);
  readonly selected = signal(0);
  readonly mentions = signal<readonly Mention[]>([]);
  readonly groups = computed(() => {
    const nodes = this.nodes();
    return kinds.map(kind => ({ kind, nodes: nodes.filter(node => referenceKind(node) === kind) }))
      .filter(group => group.nodes.length);
  });
  readonly options = computed(() => this.groups().flatMap(group => group.nodes));
  optionId(node: GraphNode): string { return `${this.id()}-${this.options().indexOf(node)}`; }
}

@Directive({
  selector: '[appGraphMentions]',
  exportAs: 'graphMentions',
  host: {
    '(input)': 'onInput($event)',
    '(focusout)': 'onFocusOut($event)',
    '(click)': 'onCaret($event)',
    '(keyup)': 'onCaretKey($event)',
    '(window:resize)': 'position()',
  },
})
export class GraphMentionsDirective implements OnDestroy {
  readonly project = input.required<string | null>({ alias: 'appGraphMentions' });
  readonly mentionDraft = input<string>();
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  private readonly container = inject(ViewContainerRef);
  private readonly injector = inject(Injector);
  private readonly id = `graph-mention-picker-${++nextPicker}`;
  private panel?: ComponentRef<GraphMentionPickerComponent>;
  private dialog?: HTMLElement;
  private request?: Subscription;
  private editor?: HTMLTextAreaElement;
  private range?: SearchRange;
  private dismissed = false;

  constructor() {
    this.host.addEventListener('keydown', this.handleKey, true);
    effect(() => {
      const draft = this.mentionDraft();
      if (draft !== undefined) this.syncMentions(draft);
    });
    effect(() => {
      this.project();
      this.close();
    });
  }

  onInput(event: Event): void {
    if ((event as InputEvent).isComposing || !(event.target instanceof HTMLTextAreaElement)) return;
    this.dismissed = false;
    this.syncMentions(event.target.value);
    this.update(event.target);
  }

  onCaret(event: Event): void {
    if (event.target instanceof HTMLTextAreaElement && this.range) this.update(event.target);
  }

  onCaretKey(event: KeyboardEvent): void {
    if (['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) this.onCaret(event);
  }

  onFocusOut(event: FocusEvent): void {
    if (event.target === this.editor) this.close();
  }

  reset(): void {
    this.close();
    this.panel?.instance.mentions.set([]);
  }

  ngOnDestroy(): void {
    this.close();
    this.host.removeEventListener('keydown', this.handleKey, true);
  }

  position(): void {
    if (this.dialog && this.editor && this.range) positionReferencePopover(this.dialog, this.editor);
  }

  private readonly handleKey = (event: KeyboardEvent): void => {
    if (!this.range || event.target !== this.editor || event.isComposing || !this.panel) return;
    const picker = this.panel.instance;
    const count = picker.options().length;
    switch (event.key) {
      case 'Escape':
        this.dismissed = true;
        this.close();
        break;
      case 'ArrowDown':
      case 'ArrowUp':
        if (!count) return;
        picker.selected.update(index => (index + (event.key === 'ArrowDown' ? 1 : -1) + count) % count);
        this.updateActiveOption();
        break;
      case 'Enter':
        if (event.shiftKey || event.ctrlKey || event.metaKey) {
          this.close();
          return;
        }
        if (count) this.insert(picker.options()[picker.selected()]);
        break;
      default:
        return;
    }
    event.preventDefault();
    event.stopPropagation();
  };

  private update(editor: HTMLTextAreaElement): void {
    const project = this.project();
    const end = editor.selectionStart;
    const match = /(?:^|\s)#([^#\r\n[\]()]*)$/.exec(editor.value.slice(0, end));
    if (!project || this.dismissed || editor.disabled || editor.readOnly || end !== editor.selectionEnd || !match
      || match[1].length > 160) {
      this.close();
      return;
    }
    this.editor = editor;
    this.range = { start: end - match[1].length - 1, end, query: match[1].trim() };
    const picker = this.ensurePanel();
    if (!this.dialog?.matches(':popover-open')) this.dialog?.showPopover();
    editor.setAttribute('aria-controls', this.id);
    // Keep textarea semantics so multiline input and existing send shortcuts work.
    editor.setAttribute('aria-haspopup', 'listbox');
    this.position();
    if (picker.query() === this.range.query) return;

    const search = this.range.query;
    picker.query.set(search);
    picker.loading.set(true);
    picker.failed.set(false);
    picker.nodes.set([]);
    picker.selected.set(0);
    this.updateActiveOption();
    this.request?.unsubscribe();
    this.request = timer(search ? 180 : 0).pipe(
      switchMap(() => this.injector.get(FocusGraphService).mentions(project, search)),
      catchError(() => of(null)),
    ).subscribe(result => {
      picker.loading.set(false);
      picker.failed.set(!result);
      picker.nodes.set(result?.nodes ?? []);
      afterNextRender(() => {
        this.position();
        this.updateActiveOption();
      }, { injector: this.injector });
    });
  }

  private ensurePanel(): GraphMentionPickerComponent {
    if (!this.panel) {
      this.panel = this.container.createComponent(GraphMentionPickerComponent);
      this.panel.setInput('id', this.id);
      this.panel.changeDetectorRef.detectChanges();
      this.dialog = (this.panel.location.nativeElement as HTMLElement).querySelector<HTMLElement>('[popover]') ?? undefined;
      this.panel.instance.picked.subscribe(node => this.insert(node));
    }
    return this.panel.instance;
  }

  private updateActiveOption(): void {
    const picker = this.panel?.instance;
    if (!this.editor || !picker || !this.range) return;
    const option = picker.options()[picker.selected()];
    if (!option) {
      this.editor.removeAttribute('aria-activedescendant');
      return;
    }
    const id = picker.optionId(option);
    this.editor.setAttribute('aria-activedescendant', id);
    this.editor.ownerDocument.getElementById(id)?.scrollIntoView({ block: 'nearest' });
  }

  private insert(node: GraphNode): void {
    const { editor, range } = this;
    const project = this.project();
    const picker = this.panel?.instance;
    if (!editor || !range || !project || !picker) return;
    const client = this.injector.get(FocusGraphService);
    const title = node.key || node.title;
    const label = title.replace(/[\\[\]]/g, '\\$&');
    const markdown = `[${label}](${client.mentionHref(project, node.id)})`;
    const mention: Mention = { project, node, markdown, title };
    picker.mentions.update(values => values.some(item => item.markdown === markdown) ? values : [...values, mention]);
    this.close();
    editor.setRangeText(markdown + ' ', range.start, range.end, 'end');
    editor.dispatchEvent(new Event('input', { bubbles: true }));
  }

  private syncMentions(draft: string): void {
    this.panel?.instance.mentions.update(items => items.filter(item => draft.includes(item.markdown)));
  }

  private close(): void {
    this.request?.unsubscribe();
    this.range = undefined;
    this.dialog?.hidePopover();
    this.panel?.instance.query.set(null);
    this.editor?.removeAttribute('aria-activedescendant');
    this.editor?.removeAttribute('aria-controls');
    this.editor?.removeAttribute('aria-haspopup');
  }
}
