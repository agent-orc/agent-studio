import {
  ChangeDetectionStrategy,
  Component,
  computed,
  input,
  output,
  inject,
  viewChild,
  viewChildren,
  ElementRef,
} from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { httpResource } from '@angular/common/http';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { AuthSessionState } from '../../../../../services/auth.service';
import { ReviewerSession } from '../../../../../services/reviewer-session.service';
import {
  partLabel,
  type Address,
  type Query,
  type Finding,
  type Latest,
  type SourceFile,
  type Coverage,
} from '../quality-data';
import { answerQuestions, product, measures, typical, type Question } from './questions';
import { connections, dimension, draft, ownRanking, picture } from './model';
import { InspectorComponent } from './inspector/inspector';
import { StageComponent } from './stage/stage';

interface Run {
  coverageCommit: string | null;
  files: { path: string; counts: Coverage | null }[];
}
@Component({
  selector: 'app-code-city',
  imports: [
    NgTemplateOutlet,
    StageComponent,
    InspectorComponent,
    SegmentedControlComponent,
    StudioIconComponent,
  ],
  templateUrl: './city.html',
  styleUrl: './city.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CityComponent {
  readonly project = input.required<string>();
  readonly data = input.required<Latest>();
  readonly files = input.required<SourceFile[]>();
  readonly items = input.required<Finding[]>();
  readonly route = input.required<Address>();
  readonly update = output<Query>();
  readonly followUp = output<{ title: string; prefill: string }>();
  private readonly inspector = viewChild.required<ElementRef<HTMLElement>>('inspector');
  private readonly stage = viewChild<StageComponent>('stage');
  private readonly choices = viewChildren<ElementRef<HTMLInputElement>>('choice');
  private readonly session = inject(AuthSessionState);
  private readonly reviewer = inject(ReviewerSession);
  readonly canCreate = computed(() => {
    const status = this.session.status();
    return (
      !this.reviewer.reviewsOnly(this.project()) &&
      (status?.profile === 'local' ||
        (status?.profile === 'networked' &&
          status.authenticated &&
          status.user &&
          !status.user.disabled &&
          status.user.role !== 'viewer'))
    );
  });
  private readonly run = httpResource<Run>(() =>
    this.files().some((f) => f.coverage?.lines)
      ? undefined
      : '/api/projects/' + encodeURIComponent(this.project()) + '/code-quality/coverage',
  );
  readonly products = computed(() => {
    const rows = this.files().filter(product),
      run = this.run.hasValue() ? this.run.value() : null;
    if (run?.coverageCommit !== this.data().commit || !run.files) return rows;
    const counts = new Map(run.files.map((f) => [f.path, f.counts]));
    return rows.map((f) => ({ ...f, coverage: counts.get(f.path) ?? f.coverage }));
  });
  readonly hasCoverage = computed(() => this.products().some((f) => f.coverage?.lines?.total));
  readonly parts = computed(() => [...new Set(this.products().map((f) => f.part))].sort());
  readonly partLabel = partLabel;
  readonly own = computed(() => this.route().question === 'own' || !!this.route().metric);
  readonly scope = computed(() =>
    this.parts().includes(this.route().part ?? '') &&
    (this.own() || this.route().question === 'ring')
      ? this.route().part
      : null,
  );
  readonly rows = computed(() =>
    this.scope() ? this.products().filter((f) => f.part === this.scope()) : this.products(),
  );
  readonly reports = computed(() => answerQuestions(this.products(), this.data(), this.items()));
  readonly active = computed(
    () => this.reports().find((q) => q.id === this.route().question) ?? this.reports()[0],
  );
  readonly report = computed(() => {
    if (this.scope() && !this.own())
      return answerQuestions(
        this.rows(),
        { ...this.data(), rings: this.data().rings?.filter((r) => r.part === this.scope()) },
        this.items(),
      ).find((q) => q.id === 'ring')!;
    return this.active();
  });
  readonly comparison = computed(() =>
    typical(
      this.reports().find((q) => q.id === 'good')!,
      this.reports().find((q) => q.id === 'risk')!,
    ),
  );
  readonly selected = computed(() => this.rows().find((f) => f.path === this.route().file));
  readonly links = computed(() => {
    const file = this.selected();
    return file ? connections(this.products(), file) : [];
  });
  readonly highest = computed(() =>
    this.own()
      ? ownRanking(this.rows(), this.route().height ?? this.route().metric)
      : this.report().rows,
  );
  readonly options = computed(() => {
    const metric = dimension(this.route().metric);
    if (measures.includes(metric)) return measures;
    // The catalog's Hot spots applies thresholds that the built-in measure omits.
    return measures.some((m) => m.label === metric.label)
      ? measures.map((m) => (m.label === metric.label ? metric : m))
      : [...measures, metric];
  });
  readonly dimensions = computed(() => this.options().filter((m) => m !== measures.at(-1)));
  readonly modes = [
    { value: '3d', label: '3D' },
    { value: 'flat', label: 'Flat' },
  ];
  readonly colour = computed(() => dimension(this.route().colour ?? this.route().metric));
  readonly height = computed(() => dimension(this.route().height ?? this.route().metric));
  readonly picture = computed(() =>
    picture(
      this.rows(),
      this.report(),
      this.selected(),
      this.route(),
      this.own(),
      this.links(),
      this.highest(),
    ),
  );

  choose(question: Question | 'own') {
    this.inspector().nativeElement.scrollTop = 0;
    this.update.emit({ question, flat: this.route().flat });
  }
  move(event: KeyboardEvent, index: number) {
    const delta: Record<string, number> = {
      ArrowDown: 1,
      ArrowRight: 1,
      ArrowLeft: -1,
      ArrowUp: -1,
    };
    if (!(event.key in delta)) return;
    event.preventDefault();
    const i = (index + delta[event.key] + this.reports().length) % this.reports().length;
    this.choices()[i].nativeElement.focus();
    this.choose(this.reports()[i].id);
  }
  change(patch: Query) {
    const r = this.route();
    this.update.emit({
      question: this.own() ? 'own' : this.active().id,
      part: this.scope(),
      metric: r.metric,
      colour: r.colour,
      height: r.height,
      flat: r.flat,
      file: r.file,
      ...patch,
    });
  }
  select(path: string | null) {
    const panel = this.inspector().nativeElement;
    panel.scrollTop = 0;
    if (path && panel.getBoundingClientRect().top >= window.innerHeight)
      panel.scrollIntoView({ block: 'start' });
    this.change({ file: path });
  }
  home() {
    if (this.selected()) this.select(null);
    this.stage()?.home();
  }
  create() {
    if (this.canCreate() && this.report().id !== 'good' && !this.own() && this.report().rows.length)
      this.followUp.emit(draft(this.report()));
  }
}
