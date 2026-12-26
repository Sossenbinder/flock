#!/usr/bin/env python3
"""A NuGet v3 feed with basic auth, for trying flock with private packages: feed.py <port> <user> <password> <folder of .nupkg>.
Each refused request is a line on stderr; a login is never printed."""
import base64, http.server, json, pathlib, re, sys

port, user, password, folder = int(sys.argv[1]), sys.argv[2], sys.argv[3], pathlib.Path(sys.argv[4])
login = "Basic " + base64.b64encode(f"{user}:{password}".encode()).decode()
packages = {}
for f in folder.glob("*.nupkg"):
    name, version = re.fullmatch(r"(.+?)\.(\d+\.\d+.*)\.nupkg", f.name).groups()
    packages.setdefault(name.lower(), {})[version.lower()] = f


class Feed(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.headers.get("Authorization") != login:
            print(f"401 {self.client_address[0]} {self.path}", file=sys.stderr, flush=True)
            return self.answer(401, b"", {"WWW-Authenticate": 'Basic realm="feed"'})
        base, parts = f"http://{self.headers['Host']}", self.path.strip("/").split("/")
        if parts == ["v3", "index.json"]:
            return self.answer(200, json.dumps({"version": "3.0.0", "resources": [
                {"@id": f"{base}/flat/", "@type": "PackageBaseAddress/3.0.0"}]}).encode())
        versions = packages.get(parts[1], {}) if len(parts) > 2 and parts[0] == "flat" else {}
        if versions and parts[2] == "index.json":
            return self.answer(200, json.dumps({"versions": list(versions)}).encode())
        if len(parts) == 4 and parts[2] in versions and parts[3].endswith(".nupkg"):
            return self.answer(200, versions[parts[2]].read_bytes())
        self.answer(404, b"")

    def answer(self, code, body, headers={}):
        self.send_response(code)
        for k, v in {**headers, "Content-Length": str(len(body))}.items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_):
        pass


http.server.ThreadingHTTPServer(("0.0.0.0", port), Feed).serve_forever()
