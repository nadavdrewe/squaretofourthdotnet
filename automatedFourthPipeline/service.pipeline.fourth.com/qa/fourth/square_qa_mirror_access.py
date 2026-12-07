"""One-day Square OAuth access for the dedicated Pipeline.London mirror tool only."""
import base64
import ctypes
import ctypes.wintypes as wintypes
import hashlib
import hmac
import http.server
import json
import os
from pathlib import Path
import re
import secrets
import time
import urllib.error
import urllib.parse
import urllib.request

APP = "sq0idp-FAqAf5Z8m7abeEur32Vz2Q"
SELLER = "MLQEAGBFY878C"
ORIGIN = "https://connect.squareup.com"
CALLBACK = "http://localhost:48672/"
SCOPES = ("ITEMS_READ", "ITEMS_WRITE", "MERCHANT_PROFILE_READ", "MERCHANT_PROFILE_WRITE")
VERSION = "2026-11-18"


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, msg, headers, newurl):
        return None


def square(path, token=None, body=None, method=None):
    if not path.startswith(("/oauth2/", "/v2/")) or "\r" in path or "\n" in path:
        raise ValueError("Invalid Square path")
    headers = {"Square-Version": VERSION, "Accept": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    if body is not None:
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(ORIGIN + path, headers=headers,
                                 data=json.dumps(body).encode("utf-8") if body is not None else None,
                                 method=method)
    with urllib.request.build_opener(NoRedirect).open(req, timeout=25) as response:
        raw = response.read(16_000_001)
    if len(raw) > 16_000_000:
        raise RuntimeError("Square response exceeded limit")
    result = json.loads(raw)
    if not isinstance(result, dict) or result.get("errors"):
        raise RuntimeError("Square reported an API error")
    return result


def verified(token):
    if not isinstance(token, str) or not re.fullmatch(r"[A-Za-z0-9._~+/-]{3,1024}=*", token):
        raise ValueError("Invalid Square bearer format")
    status = square("/oauth2/token/status", token, method="POST")
    if status.get("merchant_id") != SELLER or status.get("client_id") != APP or set(status.get("scopes", [])) != set(SCOPES):
        raise ValueError("Wrong merchant, QA app, or granted permissions")
    return status


def private_token_path():
    return Path(os.environ["LOCALAPPDATA"]) / "SquareToFourth-QA" / "pipeline-london-mirror-access.dpapi"


def dpapi(data, decrypt=False):
    class Blob(ctypes.Structure):
        _fields_ = [("size", wintypes.DWORD), ("pointer", ctypes.POINTER(ctypes.c_ubyte))]

    raw = (ctypes.c_ubyte * len(data)).from_buffer_copy(data)
    incoming, outgoing = Blob(len(data), raw), Blob()
    lib = ctypes.WinDLL("crypt32", use_last_error=True)
    call = lib.CryptUnprotectData if decrypt else lib.CryptProtectData
    call.argtypes = [ctypes.POINTER(Blob), ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p,
                     ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(Blob)]
    call.restype = wintypes.BOOL
    free = ctypes.WinDLL("kernel32", use_last_error=True).LocalFree
    free.argtypes, free.restype = [ctypes.c_void_p], ctypes.c_void_p
    if not call(ctypes.byref(incoming), None, None, None, None, 1, ctypes.byref(outgoing)):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        return ctypes.string_at(outgoing.pointer, outgoing.size)
    finally:
        ctypes.memset(outgoing.pointer, 0, outgoing.size)
        free(outgoing.pointer)
        ctypes.memset(raw, 0, len(data))


def load_token():
    token = dpapi(private_token_path().read_bytes(), decrypt=True).decode("ascii")
    verified(token)
    return token


def authorize():
    path = private_token_path()
    if path.exists():
        load_token()
        print("Verified the existing QA-only write grant.", flush=True)
        return 0
    state = secrets.token_urlsafe(32)
    verifier = secrets.token_urlsafe(64)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode("ascii")).digest()).rstrip(b"=").decode("ascii")
    url = ORIGIN + "/oauth2/authorize?" + urllib.parse.urlencode({
        "client_id": APP, "scope": " ".join(SCOPES), "session": "false", "state": state,
        "code_challenge": challenge, "redirect_uri": CALLBACK,
    })
    done = []

    class Listener(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass  # OAuth query parameters must never be logged.

        def show(self, status, body):
            data = body.encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Referrer-Policy", "no-referrer")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):
            u = urllib.parse.urlsplit(self.path)
            if u.path != "/" or self.headers.get("Host") != "localhost:48672":
                return self.show(404, "Not found.")
            try:
                query = urllib.parse.parse_qs(u.query, strict_parsing=True, max_num_fields=12)
                if len(query.get("state", [])) != 1 or not hmac.compare_digest(query["state"][0], state):
                    return self.show(400, "Invalid authorization response.")
                if "error" in query:
                    done.append(False)
                    print("Square did not grant the QA authorization. No token saved.", flush=True)
                    return self.show(400, "Square authorization was not granted.")
                if query.get("response_type", ["code"]) != ["code"] or len(query.get("code", [])) != 1:
                    return self.show(400, "Invalid authorization response.")
                grant = square("/oauth2/token", body={"client_id": APP, "grant_type": "authorization_code",
                    "code": query["code"][0], "code_verifier": verifier, "redirect_uri": CALLBACK, "short_lived": True})
                if grant.get("merchant_id") != SELLER or str(grant.get("token_type", "")).lower() != "bearer":
                    raise ValueError("Wrong Square merchant or response type")
                token = grant.get("access_token")
                verified(token)
                path.parent.mkdir(parents=True, exist_ok=True)
                with path.open("xb") as file:
                    file.write(dpapi(token.encode("ascii")))
                    file.flush()
                    os.fsync(file.fileno())
                done.append(True)
                print("Verified: Pipeline.London QA seeder, catalogue and location write access, 24-hour bearer stored encrypted.", flush=True)
                return self.show(200, "Pipeline.London QA access verified. Return to Codex. No B Bagel access changed.")
            except Exception as error:
                if not done:
                    done.append(False)
                    detail = f" (HTTP {error.code})" if isinstance(error, urllib.error.HTTPError) else ""
                    print("Square QA authorization could not be verified" + detail + ". No token was printed.", flush=True)
                return self.show(400, "The Pipeline.London QA authorization did not pass verification.")

    with http.server.HTTPServer(("127.0.0.1", 48672), Listener) as server:
        server.timeout = 1.0
        end = time.monotonic() + 7200
        print(url, flush=True)
        while not done and time.monotonic() < end:
            server.handle_request()
    if not done:
        print("The local QA authorization window expired without a valid Square callback.", flush=True)
    return 0 if done == [True] else 1


if __name__ == "__main__":
    try:
        raise SystemExit(authorize())
    except Exception as error:
        print("QA authorization could not start: " + type(error).__name__, flush=True)
        raise SystemExit(1)
