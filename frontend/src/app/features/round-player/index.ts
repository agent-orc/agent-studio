/** The player of the morning round (AGT-5607): the whole round, one member, and the progress per member. */
export { RoundPlayerComponent } from './components/round-player/round-player';
export { MemberPlayerComponent } from './components/member-player/member-player';
export { RoundPlayerService } from './services/round-player.service';
/** For a page that brings its own controls: the speaker with the marked word, the sound and the times. */
export { RoundSpeakerComponent } from './components/round-speaker/round-speaker';
export { playerHost } from './services/player-host';
export { clockText, fitRound, memberSeconds } from './models/round-fit';
export type { SpeechMember } from './models/round-speech';
