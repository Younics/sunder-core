"""Retry bounded, read-only transfers. Each repository runs independently."""
import hashlib
from http.client import IncompleteRead
import os
from pathlib import Path
import random
import re
import socket
import subprocess
import sys
import tempfile
from threading import Event, Timer
import time
from urllib.error import HTTPError, URLError

TRANSIENT_HTTP = {408, 429, 500, 502, 503, 504}
CURL_TRANSPORT = {5, 6, 7, 16, 18, 28, 52, 55, 56, 92}
TRANSPORT_ERRORS = (ConnectionError, TimeoutError, subprocess.TimeoutExpired, IncompleteRead)


def retryable(error):
    if isinstance(error, HTTPError):
        return error.code in TRANSIENT_HTTP
    if isinstance(error, URLError):
        error = error.reason
    if isinstance(error, (*TRANSPORT_ERRORS, socket.gaierror)):
        return True
    if not isinstance(error, subprocess.CalledProcessError):
        return False
    command = error.cmd[0]
    message = (error.stderr or b"").lower()
    if command == "curl" and error.returncode in CURL_TRANSPORT:
        return True
    status = re.search(rb"\(http (\d{3})\)|returned error: (\d{3})", message)
    if status:
        code = int(status[1] or status[2])
        return code in TRANSIENT_HTTP or (command == "curl" and code == 618) or (
            command == "gh" and code == 403 and b"rate limit" in message)
    return command == "gh" and any(fragment in message for fragment in (
        b"no such host", b"temporary failure in name resolution", b"connection reset",
        b"connection refused", b"i/o timeout", b"deadline exceeded", b"unexpected eof",
        b"stream error:", b"received from peer"))


def read(operation, label, *, attempts=3):
    for attempt in range(1, attempts + 1):
        try:
            return operation()
        except (OSError, IncompleteRead, subprocess.SubprocessError) as error:
            if attempt == attempts or not retryable(error):
                raise
            retry_after = error.headers.get("Retry-After", "") if isinstance(error, HTTPError) and error.headers else ""
            if retry_after.isdecimal() and int(retry_after) > 20:
                raise
            delay = max(int(retry_after) if retry_after.isdecimal() else 0,
                        2 ** (attempt - 1) + random.random())
            print(f"{label}: transient read failure ({type(error).__name__}); retrying in {delay:.1f}s "
                  f"({attempt + 1}/{attempts})", file=sys.stderr, flush=True)
            time.sleep(delay)


def command(arguments, label, *, timeout=45, env=None, attempts=3):
    return read(lambda: subprocess.check_output(arguments, stderr=subprocess.PIPE, timeout=timeout, env=env),
                label, attempts=attempts)


def verified_download(arguments, destination, size, sha256, label, *, timeout=150, reuse=False, env=None):
    """Stream into a fresh private file and expose only complete, verified bytes."""
    destination = Path(destination)
    if destination.is_symlink() or (destination.exists() and not reuse):
        raise ValueError("Download destination already exists or is a link")

    def transfer():
        with tempfile.TemporaryDirectory(prefix=".download-", dir=destination.parent) as directory:
            staged = Path(directory) / "bytes"
            command_line = arguments()
            with staged.open("xb") as output, tempfile.TemporaryFile() as errors:
                process = subprocess.Popen(command_line, stdout=subprocess.PIPE, stderr=errors, env=env)
                expired = Event()

                def stop():
                    expired.set()
                    process.kill()

                deadline = Timer(timeout, stop)
                deadline.start()
                try:
                    digest = hashlib.sha256()
                    received = 0
                    while chunk := process.stdout.read(1024 * 1024):
                        received += len(chunk)
                        if received > size:
                            raise ValueError(f"{label}: download exceeds its declared size")
                        output.write(chunk)
                        digest.update(chunk)
                    status = process.wait()
                    if expired.is_set():
                        raise subprocess.TimeoutExpired(command_line, timeout)
                    if status:
                        errors.seek(0)
                        raise subprocess.CalledProcessError(status, command_line, stderr=errors.read(8192))
                finally:
                    deadline.cancel()
                    if process.poll() is None:
                        process.kill()
                        process.wait()
                    process.stdout.close()
            if (received, digest.hexdigest()) != (size, sha256):
                raise ValueError(f"{label}: downloaded bytes differ from the expected size or SHA-256")
            try:
                os.link(staged, destination)
            except FileExistsError:
                if not reuse or destination.is_symlink() or not destination.is_file() or destination.stat().st_size != size:
                    raise ValueError("Download would replace a different destination") from None
                existing_digest = hashlib.sha256()
                with destination.open("rb") as existing:
                    while chunk := existing.read(1024 * 1024):
                        existing_digest.update(chunk)
                if existing_digest.hexdigest() != sha256:
                    raise ValueError("Download would replace different local bytes") from None

    read(transfer, label)
