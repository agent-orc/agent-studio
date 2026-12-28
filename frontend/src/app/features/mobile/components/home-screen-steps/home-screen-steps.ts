import { ChangeDetectionStrategy, Component } from '@angular/core';

/** How the iPhone adds the app to the home screen; the menu and the "Messages" sheet show the same steps. */
@Component({
  selector: 'app-mobile-home-screen-steps',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './home-screen-steps.html',
  styleUrl: './home-screen-steps.scss',
})
export class HomeScreenStepsComponent {}
