"""Read-only per-rule dashboard decision counts; no source, reasons or actors exported."""

import argparse
from contextlib import closing
import json
from pathlib import Path
import sqlite3


QUERY = Path(__file__).with_name("decision-report.sql").read_text(encoding="utf-8")


def summarize(connection):
    cursor = connection.execute(QUERY)
    columns = [column[0] for column in cursor.description]
    rows = [dict(zip(columns, row)) for row in cursor]
    if any(row["candidates"] != sum(row[state] for state in ("approved", "rejected", "pending", "deferred")) for row in rows):
        raise ValueError("Report contains an unsupported decision state; refusing incomplete counts")
    return rows


def read_report(path):
    # mode=ro fails for missing paths instead of creating an empty database.
    with closing(sqlite3.connect(Path(path).resolve().as_uri() + "?mode=ro", uri=True)) as connection:
        connection.execute("PRAGMA query_only=ON")
        return summarize(connection)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("database", type=Path, help="Explicit path to an authorized SQLite copy")
    args = parser.parse_args(argv)
    print(json.dumps(read_report(args.database), indent=2, allow_nan=False))


if __name__ == "__main__":
    main()
