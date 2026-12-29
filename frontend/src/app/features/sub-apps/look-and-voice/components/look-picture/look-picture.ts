import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal, untracked } from '@angular/core';
import type { LookMember } from '../../models/look-draft';
import { inEveryColour, isStored, pictureKey, suggestPictures, type PictureRecipe } from '../../models/member-picture-choice';
import { LookService } from '../../services/look.service';
import { LookOptionsComponent, type LookOption } from '../look-options/look-options';

/** The picture of the chosen member: large, with six suggestions and six colours. */
@Component({
  selector: 'app-look-picture',
  imports: [LookOptionsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-picture.html',
  styleUrl: './look-picture.scss',
})
export class LookPictureComponent {
  protected readonly look = inject(LookService);

  readonly member = input.required<LookMember>();

  private readonly set = computed(() => this.look.draft()?.set ?? '');
  private readonly picture = computed(() => {
    const draft = this.look.draft()!;
    return draft.members[this.member().id].pictures[draft.set];
  });
  private readonly place = computed(() => ({ member: this.member().id, set: this.set(), replaced: this.look.replaced() }));
  private readonly round = linkedSignal({ source: this.place, computation: () => 0 });
  /** Stays as it is while the person tries one after the other; another member, set or round gives a new row. */
  private readonly suggested = computed(() => {
    const [{ member, set }, round] = [this.place(), this.round()];
    return untracked(() => {
      const draft = this.look.draft()!;
      const others = this.look.members().filter(other => other.id !== member).map(other => draft.members[other.id].pictures[set]);
      return suggestPictures(set, this.member(), this.picture(), others, round, this.look.peopleModule());
    });
  });

  protected readonly image = computed(() => {
    this.look.draft();
    return this.look.image(this.picture());
  });
  protected readonly chosen = computed(() => pictureKey(this.picture()));
  protected readonly suggestions = computed(() => this.suggested().map((recipe, index) => this.option(recipe,
    'picture' in recipe ? `${recipe.picture}, ${recipe.colour.toLowerCase()}` : `Face ${index + 1}`)));
  protected readonly colours = computed(() => inEveryColour(this.picture(), this.look.peopleModule()).map(({ name, recipe }) => this.option(recipe, name)));
  protected readonly caption = computed(() => {
    const picture = this.picture();
    return isStored(picture) ? 'Stored picture' : 'picture' in picture ? `${picture.picture}, ${picture.colour.toLowerCase()}` : null;
  });
  /** Members whose picture looks like the one of the chosen member, then the other pairs of the team. */
  protected readonly alike = computed(() => {
    const id = this.member().id;
    const pairs = this.look.alike();
    const own = pairs.filter(pair => pair.some(member => member.id === id));
    return (own.length ? own : pairs).slice(0, 3).map(([first, second]) => `${first.name} and ${second.name}`);
  });

  protected choose(recipe: PictureRecipe): void {
    this.look.choosePicture(this.member().id, recipe);
  }

  protected shuffle(): void {
    this.round.update(round => round + 1);
  }

  private option(recipe: PictureRecipe, label: string): LookOption<PictureRecipe> {
    // The style of the team changes the pictures of the set People.
    this.look.draft();
    return { key: pictureKey(recipe), label, image: this.look.image(recipe), value: recipe };
  }
}
