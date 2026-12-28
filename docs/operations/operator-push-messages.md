# Push messages to a phone

A signed-in person registers a phone, and the server sends it a Web Push
message for every new question and every stuck card of that person's waiting
list. These are the groups `questions` and `stuck` of
`GET /api/operator/attention/brief` ([Operator API](operator-api.md));
finished work that waits for acceptance sends nothing. The routes need
`project.read`, like the attention list, and reach only the person's own
phones. A Viewer can use them. The Product role cannot, because it cannot read
the attention list. Tokens and runners get `403 person-required`. One write can
end another person's registration: see
[one registration per endpoint](#one-registration-per-endpoint).

## Routes

| Route | What it does |
| --- | --- |
| `GET /api/operator/push` | Returns `publicKey` for `pushManager.subscribe` and `devices`. The first call creates the key pair of the installation. |
| `PUT /api/operator/push/devices/current` | Registers the phone of this session or changes it, and returns the phone with its `id`. |
| `DELETE /api/operator/push/devices/{id}` | Removes a phone. Returns 204. |
| `POST /api/operator/push/devices/{id}/test` | Sends "Messages reach this phone." and returns 204, or `502 push-not-delivered` with a `reason`. At most three per phone and minute, then `429 push-test-limit` with `Retry-After`. |

## Register or change a phone

```json
{
  "endpoint": "https://fcm.googleapis.com/fcm/send/...",
  "p256dh": "<base64url>", "auth": "<base64url>",
  "timeZone": "Europe/Berlin",
  "name": "My phone", "mode": "question",
  "quietTime": { "from": "22:00", "to": "07:00", "enabled": true }
}
```

The first registration needs `endpoint`, `p256dh`, `auth` and `timeZone` (an
IANA name). `name` defaults to "Phone", `mode` to `question` and `quietTime` to
22:00 to 07:00, switched on. A later call can send only the fields that change;
a new endpoint needs its two keys. A person can register ten phones.

## One registration per endpoint

An endpoint belongs to one browser, so the last registration wins. When
`PUT .../devices/current` sends an endpoint that another session has registered,
the server deletes that registration in the same write, also when it belongs to
another person. The call succeeds as usual and does not report the replacement.

- The earlier person gets no more messages on this phone. It is missing from
  that person's `devices`, and its old `id` answers `404 push-device-not-found`.
- Nothing moves to the new registration. A session without a phone gets a new
  `id`, the defaults above for fields it does not send, and a new first
  comparison. A session that already has a phone keeps its own `id` and settings.
- The replaced registration does not count toward the ten phones.

## Answers and refusals

A phone in an answer has `id`, `name`, `mode`, `quietTime`, `timeZone`,
`current` (the phone of this session), `lastSuccess` and `lastError`. The
endpoint and the keys are never returned. `lastError` is `http-<status>`,
`timeout`, `unreachable`, `signing-key-missing` or `not-prepared`; a delivered
message clears it.

| Refusal | Reason |
| --- | --- |
| `400 push-endpoint-not-allowed` | The endpoint is not HTTPS on port 443 of a [supported push service](security/overview.md#push-messages-to-registered-phones-agt-5446). |
| `400 push-keys-invalid`, `push-mode-invalid`, `push-quiet-time-invalid`, `push-time-zone-invalid`, `push-name-invalid` | The named field is missing or wrong. |
| `404 push-device-not-found` | The phone does not exist or belongs to another person. |
| `404 push-disabled` | `Push:Enabled` is `false`, or the server is the public demo. |
| `409 push-device-limit` | The person has ten phones. |
| `503 push-key-unavailable` | The secret store cannot keep the key pair. |

## When a message goes out

- The server compares the list every 60 seconds. The first comparison after a
  registration only remembers what already waits.
- A phone gets at most one message in ten minutes. Items that appear in
  between go into the next message.
- In the quiet time nothing is sent. The first message after it holds
  everything new that still waits.
- After a 429, a 5xx, a timeout or a failed connection the server tries again
  1 minute after the first attempt, 5 minutes after the second and 15 minutes
  after the third. A longer `Retry-After` counts up to 30 minutes. After the
  fourth failure the items wait for the next message.
- Mode `question` names a single question or card and opens it. Mode `number`
  has only numbers and opens the list.

## End of a registration

The registration ends with its session: sign-out, expiry, revocation, a
disabled person or a lost permission delete it with the next comparison, and
nothing is sent to it before that. A session also expires after
`Security:Session:IdleMinutes` (480 by default) without use of the app, so a
phone that is not opened for that long has to register again. The phone view
does that by itself at its next start. An answer 404 or
410 of the push service deletes the registration too.

Set `Push:Enabled` to `false` to switch the messages off for the installation.
