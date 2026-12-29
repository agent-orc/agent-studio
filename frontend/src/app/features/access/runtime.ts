/**
 * Eager Access contract: the sign-in route the app shell reads at startup.
 *
 * Keep this entrypoint free of components and of `AccessService`, so the shell
 * does not pull the Access area into the initial bundle.
 */
export { TerminalSignInRouteService } from './services/terminal-sign-in-route.service';
