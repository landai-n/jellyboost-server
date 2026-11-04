#!/usr/bin/env python3
"""Seed Jellyboost "played marks" for plays that were marked by hand before the feature existed.

Jellyfin stamps a manual "mark as played" with LastPlayedDate = now. Jellyboost keeps a PlayedMarks table so the
archive policy can tell those from real plays. Marks made before the table existed are seeded here: every UserData row
of USER that is Played and whose LastPlayedDate lies in [--from, --to] becomes a mark (MarkedAt = that date,
PreviousLastPlayedDate = NULL, i.e. "never really played"). Idempotent: existing marks are left alone.

Run on the NAS host with the server STOPPED (and jellyboost.db migrated at least once by the new version):

  python3 seed-played-marks.py --user NAME --from 2026-11-03T00:00:00Z --to 2026-11-04T00:00:00Z \
      --jellyfin-db /mnt/sts/apps/jellyfin/config/data/jellyfin.db \
      --jellyboost-db /mnt/sts/apps/jellyfin/config/data/jellyboost.db [--dry-run]

Dates are stored by EF Core as text 'yyyy-MM-dd HH:mm:ss.FFFFFFF' (UTC) in both databases and Guids as upper-case text;
the values are copied verbatim, so the policy's equality check matches.
"""
import argparse
import re
import sqlite3
import sys
from datetime import datetime, timedelta, timezone

_STORED = re.compile(r"^(\d{4})-(\d\d)-(\d\d)[ T](\d\d):(\d\d):(\d\d)(?:\.(\d+))?")


def parse_stored(text):
    """Parse an EF Core SQLite DateTime text (UTC) to an aware datetime; None when it is not one."""
    m = _STORED.match(text or "")
    if not m:
        return None
    y, mo, d, h, mi, s, frac = m.groups()
    micro = int((frac or "0")[:6].ljust(6, "0"))
    return datetime(int(y), int(mo), int(d), int(h), int(mi), int(s), micro, tzinfo=timezone.utc)


def parse_arg(text):
    """Parse an ISO-8601 command line date; no zone means UTC."""
    t = text.strip()
    if t.endswith(("Z", "z")):
        t = t[:-1] + "+00:00"
    dt = datetime.fromisoformat(t)
    return dt.replace(tzinfo=timezone.utc) if dt.tzinfo is None else dt.astimezone(timezone.utc)


def find_user(jf, name):
    rows = jf.execute("SELECT Id, Username FROM Users WHERE Username = ? COLLATE NOCASE", (name,)).fetchall()
    if len(rows) != 1:
        raise SystemExit(f"user {name!r}: {len(rows)} matches in jellyfin.db")
    return rows[0][0]


def candidates(jf, user_id, start, end):
    """(ItemId, LastPlayedDate text) of the played items of the user whose date lies in the window."""
    best = {}
    for item_id, text in jf.execute(
        "SELECT ItemId, LastPlayedDate FROM UserData WHERE UserId = ? AND Played = 1 AND LastPlayedDate IS NOT NULL",
        (user_id,),
    ):
        dt = parse_stored(text)
        if dt is None or not (start <= dt <= end):
            continue
        if item_id not in best or dt > best[item_id][0]:  # several rows per item (one per user data key)
            best[item_id] = (dt, text)
    return [(i, t) for i, (_, t) in best.items()]


def seed(jellyfin_db, jellyboost_db, user, start, end, dry_run):
    jf = sqlite3.connect(f"file:{jellyfin_db}?mode=ro", uri=True)
    try:
        user_id = find_user(jf, user)
        rows = candidates(jf, user_id, start, end)
    finally:
        jf.close()

    jb = sqlite3.connect(jellyboost_db)
    try:
        if not jb.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='PlayedMarks'").fetchone():
            raise SystemExit("jellyboost.db has no PlayedMarks table: start the new Jellyboost once so it migrates, stop it, then run this")
        existing = {r[0] for r in jb.execute("SELECT ItemId FROM PlayedMarks WHERE UserId = ?", (user_id,))}
        fresh = [(i, t) for i, t in rows if i not in existing]
        print(f"user {user} ({user_id}): {len(rows)} played items in the window, {len(rows) - len(fresh)} already marked, {len(fresh)} to insert")
        if dry_run:
            print("dry run: nothing written")
            return len(fresh)
        with jb:
            jb.executemany(
                "INSERT INTO PlayedMarks (UserId, ItemId, MarkedAt, PreviousLastPlayedDate) VALUES (?, ?, ?, NULL)",
                [(user_id, i, t) for i, t in fresh],
            )
        print(f"inserted {len(fresh)} marks")
        return len(fresh)
    finally:
        jb.close()


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--user", required=True, help="Jellyfin user name")
    p.add_argument("--from", dest="start", required=True, help="window start, ISO-8601 (UTC when no zone)")
    p.add_argument("--to", dest="end", required=True, help="window end, ISO-8601 (UTC when no zone)")
    p.add_argument("--jellyfin-db", default="/mnt/sts/apps/jellyfin/config/data/jellyfin.db")
    p.add_argument("--jellyboost-db", default="/mnt/sts/apps/jellyfin/config/data/jellyboost.db")
    p.add_argument("--dry-run", action="store_true", help="print the counts, write nothing")
    a = p.parse_args(argv)
    start, end = parse_arg(a.start), parse_arg(a.end)
    if end < start:
        raise SystemExit("--to is before --from")
    seed(a.jellyfin_db, a.jellyboost_db, a.user, start, end, a.dry_run)
    return 0


if __name__ == "__main__":
    sys.exit(main())
