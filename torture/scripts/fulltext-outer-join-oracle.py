"""Exercise grouped ngram joins and view writes on disposable MySQL 8.4.11."""

import pathlib
import runpy

native = runpy.run_path(
    str(pathlib.Path(__file__).with_name("fulltext-transaction-oracle.py"))
)


def verify(client, _second):
    client.query(
        "USE probe;"
        "CREATE TABLE teams(id INT PRIMARY KEY,flag INT);"
        "CREATE TABLE people(id INT PRIMARY KEY);"
        "CREATE TABLE stories(id INT PRIMARY KEY,pid INT,body TEXT,title TEXT,"
        "KEY(pid),FULLTEXT KEY ft(body,title) WITH PARSER ngram);"
        "INSERT INTO teams VALUES(1,NULL),(2,NULL),(3,NULL),(4,NULL);"
        "INSERT INTO people VALUES(1),(2),(3);"
        "INSERT INTO stories VALUES(11,1,'生日快乐','祝福'),"
        "(22,2,'日本語','旅行'),(44,4,'生日快乐','祝福');"
        "CREATE VIEW visible AS SELECT id,pid,body AS text_body,title AS caption "
        "FROM stories WHERE pid<>4;"
        "CREATE VIEW filtered(doc_id,parent_id,b,t) AS SELECT * FROM visible;"
        "ANALYZE TABLE stories"
    )

    def check(sql, expected):
        native["expect"](sql, client.query(sql), expected)

    def write(sql, inspect, expected):
        try:
            client.query("START TRANSACTION")
            check(f"{sql};SELECT ROW_COUNT();{inspect}", expected)
        finally:
            client.query("ROLLBACK")

    score = "MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)"
    inspect = "SELECT id,flag FROM teams ORDER BY id"
    for group in (
        "people p LEFT JOIN stories d ON p.id=d.pid",
        "stories d RIGHT JOIN people p ON p.id=d.pid",
    ):
        source = f"teams t JOIN ({group}) ON t.id=p.id"
        check(
            f"SELECT t.id,d.id,ROUND({score}*1000000) FROM {source} ORDER BY t.id",
            "1\t11\t31008\n2\t22\t0\n3\tNULL\t0",
        )
        write(
            f"UPDATE {source} SET t.flag={score}>0",
            inspect,
            "3\n1\t1\n2\t0\n3\t0\n4\tNULL",
        )
        write(
            f"DELETE t FROM {source} WHERE {score} IS NULL",
            inspect,
            "0\n1\tNULL\n2\tNULL\n3\tNULL\n4\tNULL",
        )

    nested = "teams t LEFT JOIN filtered d ON t.id=d.parent_id"
    search = "MATCH(d.b,d.t) AGAINST('生日' IN BOOLEAN MODE)"
    check(f"SELECT d.* FROM {nested} WHERE {search}", "11\t1\t生日快乐\t祝福")
    write(
        f"DELETE d FROM {nested} WHERE {search}",
        "SELECT id FROM stories ORDER BY id",
        "1\n22\n44",
    )

    for name, source, team, expected in (
        ("lp", "stories s LEFT JOIN people p", "s.pid", "2\n11\n44"),
        ("rp", "people p RIGHT JOIN stories s", "s.pid", "2\n11\n44"),
        ("ln", "people p LEFT JOIN stories s", "p.id", "1\n11"),
        ("rn", "stories s RIGHT JOIN people p", "p.id", "1\n11"),
    ):
        client.query(
            f"CREATE VIEW {name} AS SELECT s.id,s.body,s.title,{team} AS team "
            f"FROM {source} ON s.pid=p.id"
        )
        check(
            "SELECT is_updatable FROM information_schema.views "
            f"WHERE table_schema='probe' AND table_name='{name}'",
            "NO",
        )
        write(
            f"UPDATE teams t LEFT JOIN {name} d ON d.team=t.id "
            f"SET d.title='new' WHERE {score}",
            "SELECT id FROM stories WHERE title='new' ORDER BY id",
            expected,
        )


if __name__ == "__main__":
    native["run"](verify)
