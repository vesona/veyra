namespace Veyra.Labs.Environments;

/// <summary>
/// The notice board: a small web app the learner packs into an image and runs. Version 1 keeps its notices in a file,
/// version 2 in PostgreSQL. Both were built and run with real Docker, and the simulated server behaves as they do.
/// </summary>
public static class NoticeBoard
{
    public const string FileRequirements = "flask==3.1.3\nwaitress==3.0.2\n";
    public const string DatabaseRequirements = "flask==3.1.3\npsycopg[binary]==3.3.11\nwaitress==3.0.2\n";

    /// <summary>Version 1. HOST, PORT and DATA_DIR are its settings.</summary>
    public const string FileApp = """"
        """The notice board. It keeps its notices in one text file, one to a line."""
        import html
        import os
        import signal
        import sys

        from flask import Flask, redirect, request
        from waitress import serve

        HOST = os.environ.get("HOST", "127.0.0.1")
        PORT = int(os.environ.get("PORT", "8000"))
        NOTICES = os.path.join(os.environ.get("DATA_DIR", "data"), "notices.txt")

        app = Flask(__name__)


        def notices():
            if not os.path.exists(NOTICES):
                return []
            with open(NOTICES, encoding="utf-8") as file:
                return file.read().splitlines()


        @app.get("/")
        def page():
            items = "".join(f"<li>{html.escape(n)}</li>\n" for n in notices())
            return f"""<!doctype html>
        <title>Notice board</title>
        <h1>Notice board</h1>
        <ul>
        {items}</ul>
        <form method="post" action="/notices"><input name="text" required><button>Pin it up</button></form>
        """


        @app.post("/notices")
        def add():
            text = " ".join(request.form.get("text", "").split())
            if not text:
                return "Write something first.\n", 400
            with open(NOTICES, "a", encoding="utf-8") as file:
                file.write(text + "\n")
            return redirect("/", 303)


        @app.get("/health")
        def health():
            return "ok\n"


        if __name__ == "__main__":
            signal.signal(signal.SIGTERM, lambda *_: sys.exit(0))
            os.makedirs(os.path.dirname(NOTICES), exist_ok=True)
            print(f"Notice board on http://{HOST}:{PORT}, notices in {NOTICES}", flush=True)
            serve(app, host=HOST, port=PORT)

        """";

    /// <summary>Version 2. DB_HOST, DB_NAME, DB_USER and DB_PASSWORD or DB_PASSWORD_FILE are its settings.</summary>
    public const string DatabaseApp = """"
        """The notice board, version 2. It keeps its notices in a PostgreSQL database."""
        import html
        import os
        import signal
        import sys

        import psycopg
        from flask import Flask, redirect, request
        from waitress import serve


        def password():
            path = os.environ.get("DB_PASSWORD_FILE")
            if not path:
                return os.environ.get("DB_PASSWORD", "")
            with open(path, encoding="utf-8") as file:
                return file.read().strip()


        DATABASE = {
            "host": os.environ.get("DB_HOST", "localhost"),
            "dbname": os.environ.get("DB_NAME", "board"),
            "user": os.environ.get("DB_USER", "board"),
            "password": password(),
            "connect_timeout": 3,
        }

        app = Flask(__name__)


        @app.get("/")
        def page():
            with psycopg.connect(**DATABASE) as db:
                rows = db.execute("SELECT text FROM notices ORDER BY id").fetchall()
            items = "".join(f"<li>{html.escape(text)}</li>\n" for (text,) in rows)
            return f"""<!doctype html>
        <title>Notice board</title>
        <h1>Notice board</h1>
        <ul>
        {items}</ul>
        <form method="post" action="/notices"><input name="text" required><button>Pin it up</button></form>
        """


        @app.post("/notices")
        def add():
            text = " ".join(request.form.get("text", "").split())
            if not text:
                return "Write something first.\n", 400
            with psycopg.connect(**DATABASE) as db:
                db.execute("INSERT INTO notices (text) VALUES (%s)", (text,))
            return redirect("/", 303)


        @app.get("/health")
        def health():
            try:
                with psycopg.connect(**DATABASE) as db:
                    db.execute("SELECT 1")
            except psycopg.OperationalError:
                return "no database\n", 503
            return "ok\n"


        if __name__ == "__main__":
            signal.signal(signal.SIGTERM, lambda *_: sys.exit(0))
            try:
                with psycopg.connect(**DATABASE) as db:
                    db.execute("CREATE TABLE IF NOT EXISTS notices (id serial PRIMARY KEY, text text NOT NULL)")
            except psycopg.OperationalError as problem:
                sys.exit(f"Cannot use the database: {problem}")
            print("Notice board on port 8000", flush=True)
            serve(app, host="0.0.0.0", port=8000)

        """";
}
