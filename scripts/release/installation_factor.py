"""Authenticator codes for disposable installation test owners."""

import base64
import hmac
import time


def authenticator_code(secret, step):
    key = base64.b32decode(secret + "=" * (-len(secret) % 8))
    digest = hmac.digest(key, step.to_bytes(8, "big"), "sha1")
    start = digest[-1] & 15
    number = int.from_bytes(digest[start:start + 4], "big") & 0x7fffffff
    return f"{number % 1000000:06d}"


def step_after(previous):
    while (step := int(time.time()) // 30) <= previous:
        time.sleep(max(0.1, (previous + 1) * 30 - time.time()))
    return step
