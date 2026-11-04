import importlib.util
import pathlib
import sqlite3
import tempfile
import unittest
from datetime import datetime, timezone

HERE = pathlib.Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("seed_played_marks", HERE / "seed-played-marks.py")
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)

USER = "11111111-1111-1111-1111-111111111111"
OTHER = "22222222-2222-2222-2222-222222222222"
A, B, C, D, E = (f"{n}AAAAAAA-0000-0000-0000-000000000000" for n in "ABCDE")


def make(tmp, with_table=True):
    jf = pathlib.Path(tmp) / "jellyfin.db"
    c = sqlite3.connect(jf)
    c.execute("CREATE TABLE Users (Id TEXT, Username TEXT)")
    c.execute("CREATE TABLE UserData (ItemId TEXT, UserId TEXT, CustomDataKey TEXT, LastPlayedDate TEXT, Played INTEGER)")
    c.executemany("INSERT INTO Users VALUES (?, ?)", [(USER, "Alice"), (OTHER, "Bob")])
    c.executemany("INSERT INTO UserData VALUES (?, ?, ?, ?, ?)", [
        (A, USER, "a", "2026-11-03 21:00:01.1234567", 1),   # in window
        (A, USER, "a2", "2026-11-03 21:00:00.5", 1),        # second key of the same item: one mark
        (B, USER, "b", "2026-11-03 22:00:00", 1),           # in window, no fraction
        (C, USER, "c", "2026-10-01 10:00:00.0000000", 1),   # before the window
        (D, USER, "d", "2026-11-03 21:30:00.0000000", 0),   # not played
        (E, OTHER, "e", "2026-11-03 21:30:00.0000000", 1),  # other user
    ])
    c.commit()
    c.close()
    jb = pathlib.Path(tmp) / "jellyboost.db"
    c = sqlite3.connect(jb)
    if with_table:
        c.execute("CREATE TABLE PlayedMarks (UserId TEXT, ItemId TEXT, MarkedAt TEXT, PreviousLastPlayedDate TEXT, PRIMARY KEY (UserId, ItemId))")
    c.commit()
    c.close()
    return str(jf), str(jb)


def run(jf, jb, *extra):
    return mod.main(["--user", "alice", "--from", "2026-11-03T00:00:00Z", "--to", "2026-11-04T00:00:00Z", "--jellyfin-db", jf, "--jellyboost-db", jb, *extra])


class SeedTests(unittest.TestCase):
    def test_seeds_window_verbatim_and_is_idempotent(self):
        with tempfile.TemporaryDirectory() as tmp:
            jf, jb = make(tmp)
            run(jf, jb)
            rows = sqlite3.connect(jb).execute("SELECT UserId, ItemId, MarkedAt, PreviousLastPlayedDate FROM PlayedMarks ORDER BY ItemId").fetchall()
            self.assertEqual(rows, [(USER, A, "2026-11-03 21:00:01.1234567", None), (USER, B, "2026-11-03 22:00:00", None)])
            run(jf, jb)
            self.assertEqual(sqlite3.connect(jb).execute("SELECT COUNT(*) FROM PlayedMarks").fetchone()[0], 2)

    def test_dry_run_writes_nothing(self):
        with tempfile.TemporaryDirectory() as tmp:
            jf, jb = make(tmp)
            run(jf, jb, "--dry-run")
            self.assertEqual(sqlite3.connect(jb).execute("SELECT COUNT(*) FROM PlayedMarks").fetchone()[0], 0)

    def test_refuses_without_table(self):
        with tempfile.TemporaryDirectory() as tmp:
            jf, jb = make(tmp, with_table=False)
            with self.assertRaises(SystemExit) as cm:
                run(jf, jb)
            self.assertIn("PlayedMarks", str(cm.exception))

    def test_unknown_user(self):
        with tempfile.TemporaryDirectory() as tmp:
            jf, jb = make(tmp)
            with self.assertRaises(SystemExit):
                mod.main(["--user", "nobody", "--from", "2026-11-03", "--to", "2026-11-04", "--jellyfin-db", jf, "--jellyboost-db", jb])

    def test_parse_stored(self):
        self.assertEqual(mod.parse_stored("2026-11-03 21:00:01.1234567"), datetime(2026, 11, 3, 21, 0, 1, 123456, tzinfo=timezone.utc))
        self.assertIsNone(mod.parse_stored("garbage"))


if __name__ == "__main__":
    unittest.main()
