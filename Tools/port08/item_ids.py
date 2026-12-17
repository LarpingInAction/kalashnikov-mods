"""Ids of the pack's items, slots and Prapor's offers, kept in item_ids.json by scope and name. Saves hold these ids, so
once one is made it never changes: renaming the mod or the guid keeps them. A name not in the file yet gets
md5("<guid>:<scope>:<name>")[:24], and save() adds it to the file.
"""
import hashlib, json, os

PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "item_ids.json")


class Ids:
    def __init__(self, guid, scope):
        self.guid, self.scope = guid, scope
        self.all = json.load(open(PATH, encoding="utf-8")) if os.path.exists(PATH) else {}
        self.ids = self.all.setdefault(scope, {})
        self.added = 0

    def __call__(self, name):
        if name not in self.ids:
            self.ids[name] = hashlib.md5(("%s:%s:%s" % (self.guid, self.scope, name)).encode()).hexdigest()[:24]
            self.added += 1
        return self.ids[name]

    def save(self):
        if self.added:
            with open(PATH, "w", encoding="utf-8", newline="\n") as f:
                json.dump(self.all, f, indent=1, sort_keys=True)
            print("item_ids.json: %d new id(s) for %s" % (self.added, self.scope))
