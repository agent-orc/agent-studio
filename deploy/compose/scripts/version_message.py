"""The message after a new version of Studio: its text, and its queue in the journal of the deploy service."""

from datetime import datetime, timezone
import fcntl
from http.client import HTTPException
import json
import os
import re
import sys
from zoneinfo import ZoneInfo

LIVE, WAITS, WENT_BACK = "live", "waits-for-owner", "went-back"
STUDIO, WEBHOOK = "studio", "webhook"
LISTED_CARDS = 5
TEXT_LIMIT = 280
# What a change means for the Owner. A sign-in change stands in the part "to do".
CHANGES = {
    "stored-data": ("changes", "how Studio stores cards"),
    "roles": ("changes", "what roles may do"),
    "server-setup": ("needs", "a change of the server setup"),
}
SENTENCES = {
    "no-way-back": "The way back to the old version could not be proven.",
    "card": "A card in it asks for your decision.",
    "cards": "Studio could not read which cards it contains.",
}
OTHER_CHANGE = "It has a change that needs your decision."
NO_QUICK_WAY_BACK = {"stored-data", "no-way-back"}
# Text of cards comes from people and models. None of these may reach a chat.
PRIVATE = re.compile(r"""
    [<>`@\\] | \w://                                        # markup, mentions, accounts and addresses
    | (?:^|[\s("'=:]) (?:~|\.{1,2})? / \w                   # absolute and relative paths
    | \b (?!and/or\b(?!/)) [\w.-]+ / [\w.-]+                 # relative paths, except the phrase "and/or"
    | \b (?:[\w-]+\.)+ [A-Za-z]{2,} \b                      # host and file names
    | \b \d{1,3} (?:\.\d{1,3}){3} \b | (?:[0-9A-Fa-f]{1,4}:){3,}   # IP addresses
    | \b [A-Za-z]\w* (?: :{1,2} | __ ) [A-Za-z]\w* | \b [A-Z][A-Z0-9]* _ \w+   # names of settings
    | \w\s*=\s*\S | (?:^|\s) --? [A-Za-z]                       # values and options
    """, re.VERBOSE)


def is_plain(text, private=()):
    """Whether a text names no host, path or setting. private holds the names and values of this installation."""
    return not PRIVATE.search(text) and not any(
        re.search(rf"(?<!\w){re.escape(word)}(?!\w)", text, re.IGNORECASE) for word in private)


def sentence(text):
    text = " ".join(text.split())
    if len(text) > TEXT_LIMIT:
        text = text[:TEXT_LIMIT].rsplit(" ", 1)[0] + "..."
    return text if text[-1:] in ".!?" else text + "."


def card_text(card, private):
    """The first sentence of the plain-language text, else the title, else None."""
    for text in ((card.get("text") or "").strip(), (card.get("title") or "").strip()):
        text = re.split(r"(?<=[.!?])\s+", text)[0] if text else ""
        if text and is_plain(text, private):
            return sentence(text)
    return None


def number(count, one, many):
    return f"1 {one}" if count == 1 else f"{count} {many}"


def news(content, private):
    """What is new, or None when Studio did not answer or the version has no card."""
    if not content:
        return None
    summary = content.get("summary")
    if summary and is_plain(summary, private):
        return "New for you: " + " ".join(summary.split())
    cards = content.get("cards") or []
    texts = [card_text(card, private) for card in cards if not card["repair"]]
    listed = [text for text in texts if text][:LISTED_CARDS]
    more, repairs = len(texts) - len(listed), len(cards) - len(texts)
    parts = [("New for you: " + " ".join(listed))] if listed else []
    if more:
        parts.append(number(more, "more change is", "more changes are") + " in this version."
                     if listed else number(more, "change is", "changes are") + " in this version.")
    if repairs:
        parts.append(number(repairs, *(("more card is a repair", "more cards are repairs") if parts
                                       else ("card is a repair", "cards are repairs"))) + " you will not notice.")
    return " ".join(parts) or None


def clock(value, content, now=None):
    """The time in the zone of the installation, with the day if it is not today."""
    try:
        zone = ZoneInfo((content or {}).get("timeZone") or "UTC")
    except (OSError, ValueError, LookupError):
        zone = ZoneInfo("UTC")
    at = datetime.fromisoformat(value.replace("Z", "+00:00")).astimezone(zone)
    day = "" if now is None or at.date() == now.astimezone(zone).date() else f"{at.day} {at:%B}, "
    return f"{day}{at:%H:%M}" + (" UTC" if zone.key == "UTC" else "")


def outage(seconds):
    if seconds is None:
        return "Studio was not reachable for a short time."
    if seconds == 0:
        return "Studio stayed reachable."
    return "Studio was not reachable for " + (
        number(seconds, "second", "seconds") if seconds < 120 else f"{round(seconds / 60)} minutes") + "."


def rules(facts):
    return list(dict.fromkeys(fact["rule"] for fact in facts.get("ownerFacts") or ()))


def changes(facts):
    """One sentence for each rule. A value that could not be compared only may have changed."""
    lines = []
    found = rules(facts)
    for rule in found:
        if rule == "sign-in":
            if len(found) == 1:
                lines.append("It changes how you sign in.")
        elif rule in CHANGES:
            verb, what = CHANGES[rule]
            unread = all(fact.get("old") is None or fact.get("new") is None
                         for fact in facts["ownerFacts"] if fact["rule"] == rule)
            lines.append(f"It may {verb.removesuffix('s')} {what}." if unread else f"It {verb} {what}.")
        else:
            lines.append(SENTENCES.get(rule, OTHER_CHANGE))
    return list(dict.fromkeys(lines))


def backup_line(content, now):
    if not content:
        return None
    backup = content.get("backup")
    if not backup:
        return "Studio knows of no usable backup."
    return f"A backup of {clock(backup['atUtc'], content, now)} exists " + (
        "and was tested." if backup["tested"] else "but was not tested.")


def live_message(facts, private=()):
    todo = ("To do: Reload open tabs once and sign in again once." if "sign-in" in rules(facts)
            else "You do not have to do anything. Reload open tabs once.")
    return "\n".join(filter(None, (
        f"Agent Studio has a new version since {clock(facts['switchedAtUtc'], facts.get('content'))}.",
        news(facts.get("content"), private),
        f"{outage(facts.get('outageSeconds'))} No running work was lost.",
        todo)))


def waiting_message(facts, private=(), now=None):
    found, content = rules(facts), facts.get("content")
    reasons = changes(facts)
    if NO_QUICK_WAY_BACK & set(found):
        reasons.append("After the switch there is no quick way back to the old version.")
        reasons.append(backup_line(content, now or datetime.now(timezone.utc)))
    todo = ('To do: Open "Studio version" and press "Start this version", or leave it. '
            "Without your click nothing happens.")
    return "\n".join((
        "A new version of Agent Studio is ready and waits for you.",
        " ".join(filter(None, reasons)),
        " ".join(filter(None, (news(content, private), "The change was tried on a copy of your data and worked."))),
        todo + (" Afterwards sign in again once." if "sign-in" in found else "")))


def went_back_message(facts):
    """cause is version or outside after a failed check, and None when the switch itself did not end well."""
    at, cause = clock(facts["wentBackAtUtc"], facts.get("content")), facts.get("cause")
    lines = [f"A new version of Agent Studio did not work as it should. The old version runs again since {at}." if cause
             else f"The switch to a new version of Agent Studio did not succeed. The old version runs again since {at}.",
             f"{outage(facts.get('outageSeconds'))} Nothing you entered was lost."]
    if cause == "outside":
        lines.append("The old version has the same problem, so the new version is not the cause. "
                     "No further version starts until the cause is found.")
        lines.append("To do: Ask the operator of Studio to find the cause. Reload open tabs once.")
    else:
        if cause:
            lines.append("This version is not tried again.")
        lines.append("You do not have to do anything. Reload open tabs once.")
    return "\n".join(lines)


class Outbox:
    """One file per message. It moves from queue to sent when each receiver of the message has accepted it."""

    def __init__(self, root, write, sync):
        self.root, self.write, self.sync = root, write, sync
        self.queue, self.sent = root / "queue", root / "sent"

    def knows(self, message_id):
        # A message moves from queue to sent, so this order never misses it.
        return any((folder / f"{message_id}.json").exists() for folder in (self.queue, self.sent))

    def add(self, message_id, event, text, at, receivers):
        """Queue a message once. A webhook that is configured later is not among its receivers."""
        if self.knows(message_id):
            return
        for folder in (self.root, self.queue, self.sent):
            folder.mkdir(mode=0o700, exist_ok=True)
        self.write(self.queue / f"{message_id}.json", {
            "id": message_id, "event": event, "text": text, "atUtc": at, "waitingFor": list(receivers)})
        self.sync(self.queue)

    def deliver(self, senders, configured, lost):
        """Try each queued message once. A receiver that does not answer gets no further message in this pass."""
        if not self.queue.is_dir():
            return
        with (self.root / "lock").open("a") as lock:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                # The other pass delivers them.
                return
            silent = set()
            queued = [(path, json.loads(path.read_text())) for path in self.queue.glob("*.json")]
            for path, message in sorted(queued, key=lambda item: (item[1]["atUtc"], item[1]["id"])):
                for receiver in list(message["waitingFor"]):
                    if receiver in configured:
                        if receiver in silent or receiver not in senders:
                            continue
                        try:
                            senders[receiver](message)
                        # A stop signal raises another kind of error and ends the pass.
                        except (OSError, ValueError, HTTPException) as error:
                            if lost(error):
                                silent.add(receiver)
                            # The address of a webhook is a secret, and an error can contain it.
                            print(f"{receiver} did not accept message {message['id']}, it stays queued: "
                                  f"{type(error).__name__} {getattr(error, 'code', '')}".rstrip(),
                                  file=sys.stderr, flush=True)
                            continue
                    message["waitingFor"].remove(receiver)
                    self.write(path, message)
                    self.sync(self.queue)
                if not message["waitingFor"]:
                    os.replace(path, self.sent / path.name)
                    self.sync(self.sent)
                    self.sync(self.queue)
