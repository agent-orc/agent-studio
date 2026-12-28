import { describe, expect, it } from 'vitest';
import { messageRepair, messageState, type MessageFacts } from './message-state';

const ENDPOINT = 'https://push.example/one';
const on: MessageFacts = {
  serviceWorker: true, secure: true, iphone: false, homeScreen: false, permission: 'granted', subscription: ENDPOINT,
  server: { refused: false, registered: true, endpoint: ENDPOINT },
};
const nobody = { refused: false, registered: false, endpoint: null };

describe('messageState', () => {
  it('is on when the browser and the server have the same subscription', () => {
    expect(messageState(on)).toBe('on');
    expect(messageState({ ...on, iphone: true, homeScreen: true })).toBe('on');
  });

  it('is off without a subscription, and for a phone the server does not know', () => {
    expect(messageState({ ...on, permission: 'default', subscription: null, server: nobody })).toBe('off');
    expect(messageState({ ...on, subscription: null })).toBe('off');
    expect(messageState({ ...on, server: nobody })).toBe('off');
  });

  it('is blocked when the person refused messages', () => {
    expect(messageState({ ...on, permission: 'denied', subscription: null, server: nobody })).toBe('blocked');
  });

  it('needs the home screen on the iPhone, where Safari itself has no push messages', () => {
    expect(messageState({ ...on, iphone: true, serviceWorker: false, permission: 'default', subscription: null, server: nobody })).toBe('needs-install');
  });

  it('is unavailable without a service worker, without a secure connection and when the server refuses', () => {
    expect(messageState({ ...on, serviceWorker: false })).toBe('unavailable');
    expect(messageState({ ...on, secure: false, iphone: true })).toBe('unavailable');
    expect(messageState({ ...on, iphone: true, server: { ...nobody, refused: true } })).toBe('unavailable');
  });

  it('is off for a renewed endpoint until the phone is registered again', () => {
    const renewed = { ...on, subscription: 'https://push.example/two' };
    expect(messageState(renewed)).toBe('off');
    expect(messageRepair(renewed, true)).toBe('register');
  });
});

describe('messageRepair', () => {
  it('leaves a matching pair and a phone without messages alone', () => {
    expect(messageRepair(on, true)).toBeNull();
    expect(messageRepair({ ...on, subscription: null, server: nobody }, false)).toBeNull();
  });

  it('registers again when the server lost the phone', () => {
    expect(messageRepair({ ...on, server: { ...nobody, endpoint: ENDPOINT } }, true)).toBe('register');
  });

  it('removes a phone whose browser has no subscription', () => {
    expect(messageRepair({ ...on, subscription: null }, true)).toBe('remove');
  });

  it('ends a subscription another person left in this browser', () => {
    expect(messageRepair({ ...on, server: nobody }, false)).toBe('end');
  });
});
