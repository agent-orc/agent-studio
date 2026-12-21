"""Read the registry's active and archived card inventory through its API."""
from urllib.parse import urlencode

import rehearsal_receipts as proof


def card_keys(get, project_id):
    query = {"project": project_id, "includeFixtures": "true"}
    cards = get("/api/tasks/?" + urlencode(query))
    offset = 0
    while True:
        page = get("/api/tasks/archive?" + urlencode(dict(query, offset=offset, limit=200)))
        cards.extend(page["items"])
        offset += len(page["items"])
        if offset >= page["total"]:
            break
        proof.require(bool(page["items"]), "incomplete archive inventory")
    keys = [card["key"] for card in cards]
    proof.require(all(keys), "card inventory has missing identities")
    return set(keys)
