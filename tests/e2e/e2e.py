"""Prova completa su un server Jellyfin vero: installazione dal repository, unione, separazione, riparazione.

Uso: python e2e.py --server CARTELLA_JELLYFIN --version 10.11.0 --packages CARTELLA_CON_MANIFEST_E_ZIP
"""
import argparse
import functools
import http.server
import json
import os
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

PORT = 18096
REPO_PORT = 18200
BASE = f"http://127.0.0.1:{PORT}"
PLUGIN = "Version Merge"


class Server:
    def __init__(self, folder: Path, work: Path, ffmpeg: str):
        self.exe = folder / ("jellyfin.exe" if os.name == "nt" else "jellyfin")
        self.work, self.ffmpeg, self.process = work, ffmpeg, None
        self.auth = 'MediaBrowser Client="e2e", Device="ci", DeviceId="e2e", Version="1"'
        self.user = ""
        (work / "config").mkdir(parents=True)
        (work / "config" / "network.xml").write_text(
            '<?xml version="1.0" encoding="utf-8"?><NetworkConfiguration>'
            f"<InternalHttpPort>{PORT}</InternalHttpPort><PublicHttpPort>{PORT}</PublicHttpPort>"
            "<AutoDiscovery>false</AutoDiscovery>"
            "<LocalNetworkAddresses><string>127.0.0.1</string></LocalNetworkAddresses>"
            "</NetworkConfiguration>", encoding="utf-8")

    def request(self, method, path, body=None, auth=True):
        data = json.dumps(body).encode() if body is not None else (b"" if method == "POST" else None)
        request = urllib.request.Request(BASE + path, data=data, method=method)
        if auth:
            request.add_header("Authorization", self.auth)
        if body is not None:
            request.add_header("Content-Type", "application/json")
        with urllib.request.urlopen(request, timeout=180) as response:
            content = response.read()
        return json.loads(content) if content else None

    def start(self):
        output = open(self.work / "server.txt", "ab")
        args = [str(self.exe), "--ffmpeg", self.ffmpeg]
        if not (self.exe.parent / "jellyfin-web").exists():
            args.append("--nowebclient")
        for name in ("data", "config", "cache", "log"):
            args += [f"--{name}dir", str(self.work / name)]
        self.process = subprocess.Popen(args, stdout=output, stderr=output)
        for _ in range(180):
            time.sleep(1)
            if self.process.poll() is not None:
                raise RuntimeError(f"Il server si è chiuso con codice {self.process.returncode}")
            try:
                # Risponde solo il server vero, non quello provvisorio di avvio.
                self.request("GET", "/Branding/Configuration", auth=False)
                version = self.request("GET", "/System/Info/Public", auth=False)["Version"]
                time.sleep(2)
                return version
            except (urllib.error.URLError, OSError, KeyError, ValueError):
                continue
        raise RuntimeError("Il server non è partito in tempo")

    def stop(self):
        if self.process is None or self.process.poll() is not None:
            return
        try:
            self.request("POST", "/System/Shutdown")
        except (urllib.error.URLError, OSError):
            pass
        try:
            self.process.wait(40)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()

    def setup(self):
        password = secrets.token_hex(16)
        self.request("POST", "/Startup/Configuration",
                     {"UICulture": "it", "MetadataCountryCode": "IT", "PreferredMetadataLanguage": "it"})
        self.request("GET", "/Startup/User")
        self.request("POST", "/Startup/User", {"Name": "prova", "Password": password})
        self.request("POST", "/Startup/Complete")
        login = self.request("POST", "/Users/AuthenticateByName", {"Username": "prova", "Pw": password})
        self.user = login["User"]["Id"]
        self.auth += f', Token="{login["AccessToken"]}"'

    def add_library(self, name, kind, folder, types):
        options = {
            "PathInfos": [{"Path": str(folder)}],
            "EnableRealtimeMonitor": False,
            "TypeOptions": [{"Type": t, "MetadataFetchers": [], "ImageFetchers": []} for t in types],
        }
        self.request("POST", f"/Library/VirtualFolders?name={name}&collectionType={kind}&refreshLibrary=false",
                     {"LibraryOptions": options})

    def run_task(self, key):
        # Jellyfin avvia da solo una scansione iniziale: va lasciata finire.
        for _ in range(300):
            task = next(t for t in self.request("GET", "/ScheduledTasks") if t["Key"] == key)
            if task["State"] == "Idle" and (key != "RefreshLibrary" or task.get("LastExecutionResult")):
                break
            time.sleep(1)
        before = (task.get("LastExecutionResult") or {}).get("StartTimeUtc")
        self.request("POST", f"/ScheduledTasks/Running/{task['Id']}")
        for _ in range(300):
            time.sleep(1)
            now = self.request("GET", f"/ScheduledTasks/{task['Id']}")
            result = now.get("LastExecutionResult") or {}
            if now["State"] == "Idle" and result.get("StartTimeUtc") != before:
                if result["Status"] != "Completed":
                    raise RuntimeError(f"Attività {key}: {result}")
                return
        raise RuntimeError(f"Attività {key} non terminata")

    def scan(self):
        self.run_task("RefreshLibrary")
        time.sleep(2)

    def wait_analysis(self):
        """Senza plugin la 10.11.0 termina la scansione prima di aver analizzato tutti i file."""
        for _ in range(90):
            items = self.request("GET", f"/Items?userId={self.user}&recursive=true&includeItemTypes=Episode,Movie")["Items"]
            if items and all(i.get("RunTimeTicks") for i in items):
                return
            time.sleep(1)
        print("    analisi dei file incompleta", flush=True)

    def episodes(self):
        """Elenco visibile all'utente: {'E01': [numero di versioni per ogni voce]}."""
        series = self.request("GET", f"/Items?userId={self.user}&recursive=true&includeItemTypes=Series")["Items"][0]
        items = self.request("GET", f"/Shows/{series['Id']}/Episodes?userId={self.user}&fields=MediaSources")["Items"]
        result = {}
        for item in items:
            key = f"E{item.get('IndexNumber') or 0:02}"
            if item.get("IndexNumberEnd"):
                key += f"-E{item['IndexNumberEnd']:02}"
            result.setdefault(key, []).append(len(item["MediaSources"]))
        return dict(sorted(result.items()))

    def movies(self):
        items = self.request(
            "GET", f"/Items?userId={self.user}&recursive=true&includeItemTypes=Movie&fields=MediaSources")["Items"]
        return [len(i["MediaSources"]) for i in items]


failures = []


def check(label, actual, expected):
    ok = actual == expected
    print(f"{'OK ' if ok else 'NO '} {label}: {actual}" + ("" if ok else f"  (atteso {expected})"), flush=True)
    if not ok:
        failures.append(label)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--packages", type=Path)
    parser.add_argument("--ffmpeg", default=shutil.which("ffmpeg"))
    parser.add_argument("--baseline-only", action="store_true", help="si ferma prima di installare il plugin")
    args = parser.parse_args()

    work = Path(tempfile.mkdtemp(prefix="version-merge-"))
    season = work / "media" / "tv" / "Serie Prova (2020)" / "Season 01"
    films = work / "media" / "film"

    def video(path: Path, size, seconds=20):
        path.parent.mkdir(parents=True, exist_ok=True)
        subprocess.run([args.ffmpeg, "-v", "error", "-f", "lavfi", "-i", f"color=c=blue:s={size}:r=5:d={seconds}",
                        "-c:v", "libx264", "-preset", "ultrafast", "-y", str(path)], check=True)

    video(season / "S01E01" / "Serie Prova S01E01 - 1080p.mkv", "1920x1080")
    video(season / "S01E01 bis" / "Serie Prova S01E01 - 720p.mkv", "1280x720")
    video(season / "S01E02" / "Serie Prova S01E02 - 1080p.mkv", "1920x1080")
    video(season / "S01E02" / "Serie Prova S01E02 - 720p.mkv", "1280x720")
    video(season / "Serie Prova S01E03 - 1080p.mkv", "1920x1080")
    video(season / "Serie Prova S01E03 - 720p.mkv", "1280x720")
    video(season / "S01E04" / "Serie Prova S01E04.mkv", "1280x720")
    video(season / "doppi" / "Serie Prova S01E04-E05.mkv", "1280x720")
    video(season / "a" / "Serie Prova S01E06 - A.mkv", "1920x1080", 40)
    video(season / "b" / "Serie Prova S01E06 - B.mkv", "1280x720", 10)
    name = "Film Uno (2001) [tmdbid-999001]"
    video(films / f"{name} FHD" / f"{name}.mkv", "1920x1080")
    video(films / f"{name} HD" / f"{name}.mkv", "1280x720")

    single = {"E04": [1], "E04-E05": [1], "E06": [1, 1]}
    merged = {"E01": [2], "E02": [2], "E03": [2], **single}

    web = None
    server = Server(args.server.resolve(), work, args.ffmpeg)
    try:
        check("versione del server", server.start().startswith(args.version), True)
        server.setup()
        server.add_library("Serie", "tvshows", season.parent.parent, ["Series", "Season", "Episode"])
        server.add_library("Film", "movies", films, ["Movie"])
        server.scan()
        server.wait_analysis()
        baseline = server.episodes()
        print("    senza plugin:", baseline, server.movies(), flush=True)
        check("senza plugin E01 è doppio", baseline["E01"], [1, 1])
        if args.version.startswith("10."):
            check("senza plugin E02 è doppio", baseline["E02"], [1, 1])
        if args.baseline_only:
            return

        handler = functools.partial(http.server.SimpleHTTPRequestHandler, directory=str(args.packages.resolve()))
        web = http.server.ThreadingHTTPServer(("127.0.0.1", REPO_PORT), handler)
        threading.Thread(target=web.serve_forever, daemon=True).start()
        server.request("POST", "/Repositories",
                       [{"Name": "prova", "Url": f"http://127.0.0.1:{REPO_PORT}/manifest.json", "Enabled": True}])
        package = next(p for p in server.request("GET", "/Packages") if p["name"] == PLUGIN)
        server.request("POST", f"/Packages/Installed/{urllib.parse.quote(PLUGIN)}?assemblyGuid={package['guid']}")
        for _ in range(30):
            time.sleep(1)
            if any(p["Name"] == PLUGIN for p in server.request("GET", "/Plugins")):
                break
        server.stop()
        server.start()

        plugin = next(p for p in server.request("GET", "/Plugins") if p["Name"] == PLUGIN)
        revision = "1011" if args.version.startswith("10.") else "1200"
        check("plugin attivo", plugin["Status"], "Active")
        check("build giusta per il server", plugin["Version"].rsplit(".", 1)[-1], revision)

        def groups():
            # La chiave è la sigla finale del titolo, per esempio "S01E01".
            return {g["Title"].split()[-1]: g for g in server.request("GET", "/VersionMerge/Preview")}

        task = next(t for t in server.request("GET", "/ScheduledTasks") if t["Key"] == "VersionMergeMergeAll")
        check("attività notturna programmata", [t["Type"] for t in task["Triggers"]], ["DailyTrigger"])

        preview = groups()
        check("anteprima E01", preview["S01E01"]["Status"], "pending")
        check("anteprima E06, durate diverse", preview["S01E06"]["Status"], "skipped")
        check("l'anteprima non scrive", server.episodes(), baseline)

        server.scan()
        check("episodi dopo la scansione", server.episodes(), merged)
        check("film dopo la scansione", server.movies(), [2])
        main_version = next(v for v in groups()["S01E01"]["Versions"] if v["IsPrimary"])
        check("principale a risoluzione più alta", main_version["Width"], 1920)
        again = server.request("POST", "/VersionMerge/Run")
        check("seconda esecuzione senza modifiche",
              (again["Merged"], again["Repaired"], again["Failed"]), (0, 0, 0))
        server.scan()
        check("stabile dopo un'altra scansione", server.episodes(), merged)

        server.request("POST", f"/VersionMerge/Split/{main_version['Id']}?exclude=true")
        check("E01 separato", server.episodes()["E01"], [1, 1])
        server.scan()
        check("E01 escluso resta separato", server.episodes()["E01"], [1, 1])
        excluded = server.request("GET", "/VersionMerge/Exclusions")
        check("video esclusi", len(excluded), 2)
        for item in excluded:
            server.request("DELETE", f"/VersionMerge/Exclusions/{item['Id']}")
        server.scan()
        check("E01 riammesso e riunito", server.episodes()["E01"], [2])

        (season / "S01E01" / "Serie Prova S01E01 - 1080p.mkv").unlink()
        (season / "S01E02" / "Serie Prova S01E02 - 1080p.mkv").unlink()
        server.scan()
        now = server.episodes()
        check("E01 visibile senza il vecchio principale", now["E01"], [1])
        check("E02 visibile senza il vecchio principale", now["E02"], [1])
        video(season / "S01E01" / "Serie Prova S01E01 - 2160p.mkv", "3840x2160")
        video(season / "S01E02" / "Serie Prova S01E02 - 2160p.mkv", "3840x2160")
        server.scan()
        check("nuove versioni 4K unite", server.episodes(), merged)

        server.stop()
        server.start()
        check("unioni conservate dopo il riavvio", (server.episodes(), server.movies()), (merged, [2]))

        path = f"/Plugins/{plugin['Id']}/Configuration"
        config = server.request("GET", path)
        config["RunAfterLibraryScan"] = False
        server.request("POST", path, config)
        server.run_task("VersionMergeSplitAll")
        check("separa tutto: E01", server.episodes()["E01"], [1, 1])
        check("separa tutto: film", server.movies(), [1, 1])
        server.scan()
        check("automatismo disattivato", server.episodes()["E01"], [1, 1])
        server.run_task("VersionMergeMergeAll")
        check("attività pianificata", (server.episodes(), server.movies()), (merged, [2]))

        try:
            server.request("GET", "/VersionMerge/Preview", auth=False)
            status = 200
        except urllib.error.HTTPError as error:
            status = error.code
        check("accesso negato senza login", status, 401)
    finally:
        server.stop()
        if web:
            web.shutdown()
        print("--- log rilevanti")
        for log in sorted((work / "log").glob("*.log")):
            for line in log.read_text(encoding="utf-8", errors="replace").splitlines():
                if re.search(r"VersionMerge|\[ERR\]|\[FTL\]", line) and "Kestrel" not in line:
                    print(line[:300])
        shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    main()
    print(f"\nControlli non superati: {len(failures)}")
    sys.exit(1 if failures else 0)
