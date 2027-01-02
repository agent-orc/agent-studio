"""The texts of the messages about a new version, from fixed test data."""

from datetime import datetime, timezone
from pathlib import Path
import sys
import unittest

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from version_message import is_plain, live_message, waiting_message, went_back_message  # noqa: E402


def card(text=None, title="A title", repair=False):
    return {"title": title, "text": text, "repair": repair}


def fact(rule, old=1, new=2):
    return {"rule": rule, "subject": "subject", "old": old, "new": new}


def content(*cards, **values):
    return {"timeZone": "Europe/Berlin", "summary": None, "cards": list(cards), "backup": None, **values}


NOW = datetime(2026, 12, 28, 12, 0, tzinfo=timezone.utc)
# Example 1 of AGT-5539: switch at 14:12 in Berlin, 52 s, three cards with a text for users and 12 repairs.
LIVE = {
    "switchedAtUtc": "2026-12-28T13:12:09+00:00", "outageSeconds": 52, "ownerFacts": [],
    "content": content(
        card("An approval now says in one sentence what will happen."),
        card("The team chart shows who reports to whom. This helps new members."),
        card("Project settings have tabs."),
        *[card("A repair.", repair=True)] * 12),
}
# Example 2 of AGT-5539: stored data changes, users must sign in again, backup of 11:30 in Berlin.
WAITS = {
    "ownerFacts": [fact("stored-data", 48, 49), fact("sign-in", "1" * 64, "2" * 64)],
    "content": content(card("You can search in archived cards."),
                       backup={"atUtc": "2026-12-28T10:30:00+00:00", "tested": True}),
}


class ExampleTests(unittest.TestCase):
    maxDiff = None

    def test_live(self):
        self.assertEqual(live_message(LIVE), (
            "Agent Studio has a new version since 14:12.\n"
            "New for you: An approval now says in one sentence what will happen. The team chart shows who reports to whom. "
            "Project settings have tabs. 12 more cards are repairs you will not notice.\n"
            "Studio was not reachable for 52 seconds. No running work was lost.\n"
            "You do not have to do anything. Reload open tabs once."))

    def test_waits_for_the_owner(self):
        self.assertEqual(waiting_message(WAITS, now=NOW), (
            "A new version of Agent Studio is ready and waits for you.\n"
            "It changes how Studio stores cards. After the switch there is no quick way back to the old version. "
            "A backup of 11:30 exists and was tested.\n"
            "New for you: You can search in archived cards. The change was tried on a copy of your data and worked.\n"
            'To do: Open "Studio version" and press "Start this version", or leave it. Without your click nothing happens. '
            "Afterwards sign in again once."))


class TextTests(unittest.TestCase):
    def test_went_back(self):
        facts = {"wentBackAtUtc": "2026-12-28T13:40:00+00:00", "outageSeconds": 125, "content": content()}
        for cause, expected in (
                (None, ["did not succeed", "You do not have to do anything"]),
                ("version", ["did not work as it should", "is not tried again", "You do not have to do anything"]),
                ("outside", ["the new version is not the cause", "To do: Ask the operator"])):
            text = went_back_message({**facts, "cause": cause})
            for part in (*expected, "since 14:40.", "for 2 minutes. Nothing you entered was lost."):
                self.assertIn(part, text)

    def test_todo_follows_the_facts_and_not_the_texts(self):
        text = "To do: sign in again and call the operator."
        facts = {**LIVE, "content": content(card(text), summary=text)}
        self.assertTrue(live_message(facts).endswith("\nYou do not have to do anything. Reload open tabs once."))
        self.assertIn("sign in again once", live_message({**facts, "ownerFacts": [fact("sign-in")]}).splitlines()[-1])

    def test_each_owner_fact_has_a_sentence(self):
        for facts, expected in (
                ([fact("roles")], "It changes what roles may do."),
                ([fact("sign-in")], "It changes how you sign in."),
                ([fact("server-setup", [], ["compose.yaml"])], "It needs a change of the server setup."),
                ([fact("stored-data", None, None)], "It may change how Studio stores cards. "),
                ([fact("stored-data"), fact("stored-data")], "It changes how Studio stores cards. "),
                ([fact("no-way-back")], "could not be proven. After the switch there is no quick way back"),
                ([{"rule": "card", "subject": "AGT-1"}], "A card in it asks for your decision."),
                ([{"rule": "cards", "subject": "cards"}], "could not read which cards"),
                ([fact("rule-of-a-later-version")], "It has a change that needs your decision.")):
            with self.subTest(facts=facts):
                line = waiting_message({"ownerFacts": facts, "content": None}, now=NOW).splitlines()[1]
                self.assertIn(expected, line + " ")
                self.assertNotIn("AGT-1", line)

    def test_backup_of_another_day_untested_and_missing(self):
        def line(backup):
            return waiting_message({**WAITS, "content": content(backup=backup)}, now=NOW).splitlines()[1]

        self.assertIn("A backup of 26 December, 23:30 exists but was not tested.",
                      line({"atUtc": "2026-12-26T22:30:00+00:00", "tested": False}))
        self.assertIn("Studio knows of no usable backup.", line(None))

    def test_content_without_texts(self):
        def second(*cards, **values):
            return live_message({**LIVE, "content": content(*cards, **values)}).splitlines()[1]

        self.assertEqual(second(card(title="Search in the archive")), "New for you: Search in the archive.")
        self.assertEqual(second(card(repair=True)), "1 card is a repair you will not notice.")
        self.assertEqual(second(card("One."), summary="A better summary."), "New for you: A better summary.")
        many = second(*[card(f"Text {index}.") for index in range(7)], card(repair=True))
        self.assertTrue(many.endswith("Text 4. 2 more changes are in this version. 1 more card is a repair you will not notice."))
        for missing in (None, content(), content(cards=None)):
            text = live_message({**LIVE, "content": missing, "outageSeconds": None})
            self.assertEqual(len(text.splitlines()), 3)
            self.assertIn("for a short time", text)
        self.assertIn("since 13:12 UTC.", live_message({**LIVE, "content": None}))

    def test_no_host_name_path_or_setting_value(self):
        private = ("runner-01", "s3cret-value")
        for text in ("Runs on runner-01 now.", "The host studio.example.org moved.", "Reads /etc/agent/x.json.",
                     "See ~/notes.", "Set BATCH_LIMIT to 3.", "Cards:ReaderLanguage is new.", "Uses limit=30.", "Uses limit = 30.",
                     "The value is S3CRET-value.", "Open https://studio.", "Answers on 10.0.0.12.", "Changes docs/start/README.",
                     "Edits compose.yaml.", "Use --force.", "Ask agent@kori.", "Hello <!channel>.", r"In C:\data.",
                     "Security__Profile is on.", "Files moved to data/archive."):
            with self.subTest(text=text):
                self.assertFalse(is_plain(text, private))
                message = live_message({**LIVE, "content": content(card(text, title=text), card(text, title="A fine title"),
                                                                   summary=text)}, private)
                self.assertIn("New for you: A fine title. 1 more change is in this version.", message)
                self.assertNotIn(text.rstrip("."), message)
        for text in ("At 14:12 the board and/or the list reload.", "Costs drop by 3.5 percent.", "It works - finally.",
                     'A click on "Start" is enough.'):
            self.assertTrue(is_plain(text, private), text)


if __name__ == "__main__":
    unittest.main()
