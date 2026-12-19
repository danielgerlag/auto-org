"""Host-side Zero-Secret Egress Credential Proxy for Python agent sandboxes."""
from __future__ import annotations

import base64
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import select
import shlex
import shutil
import socket
import ssl
import subprocess
import tempfile
import threading
import time
from typing import Any, Callable
from urllib.error import HTTPError, URLError
from urllib.parse import SplitResult, quote, unquote, urlsplit
from urllib.request import HTTPRedirectHandler, HTTPSHandler, Request, build_opener

from .sandbox import SandboxAuditEvent, SandboxError, SandboxRuntimeHooks, utc_now_iso

MAX_PROXY_BODY_BYTES = 10 * 1024 * 1024
SIGNED_TOKEN_PREFIX = "aorg_pxs1."
DEFAULT_LEASE_TTL_SEC = 3600
REDACTED_PLACEHOLDER = "[REDACTED]"
MAX_PROXY_RESPONSE_BYTES = 50 * 1024 * 1024
DAYTONA_MAX_NETWORK_ALLOW_LIST_ENTRIES = 10
CONTAINER_PROXY_CA_PATH = "/tmp/.aorg-proxy-ca.pem"
CONTAINER_PROXY_CA_BUNDLE_PATH = "/tmp/.aorg-proxy-ca-bundle.pem"
CONTAINER_PROXY_CURL_HOME_PATH = "/tmp/.aorg-proxy-curl"
_DNS_HOST_RE = re.compile(r"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*$")


def is_valid_tls_host(host: str | None) -> bool:
    normalized = normalize_tls_host(host)
    if not normalized or len(normalized) > 253:
        return False
    try:
        ipaddress.ip_address(normalized)
        return True
    except ValueError:
        return bool(_DNS_HOST_RE.match(normalized))


def _read_bounded_response(resp: Any, max_bytes: int = MAX_PROXY_RESPONSE_BYTES) -> bytes | None:
    chunks: list[bytes] = []
    total = 0
    while True:
        part = resp.read(32768)
        if not part:
            break
        total += len(part)
        if total > max_bytes:
            return None
        chunks.append(part)
    return b"".join(chunks)


def _set_header_case_insensitive(headers: dict[str, str], name: str, value: str) -> None:
    target = name.lower()
    for existing in [k for k in headers if k.lower() == target]:
        del headers[existing]
    headers[name] = value


def parse_proxy_tls_intercept_mode(raw: Any) -> str:
    if raw is None:
        return "off"
    if isinstance(raw, bool):
        return "credentials" if raw else "off"
    val = str(raw).strip().lower()
    if val in ("", "off", "false", "none", "0"):
        return "off"
    if val in ("credentials", "creds", "true", "1"):
        return "credentials"
    if val == "all":
        return "all"
    raise SandboxError(
        "PROVIDER_ERROR",
        f"Invalid [sandboxes].proxy_tls_intercept '{raw}': expected 'off', 'credentials', or 'all'.",
    )


def normalize_tls_host(host: str | None) -> str:
    if not host or not host.strip():
        return ""
    return host.strip().strip("[]").rstrip(".").lower()


def populate_proxy_ca_env(env: dict[str, str], ca_cert_path: str, ca_bundle_path: str, curl_home_path: str) -> None:
    env["AORG_PROXY_CA_CERT"] = ca_cert_path
    env["AORG_PROXY_CA_BUNDLE"] = ca_bundle_path
    env["SSL_CERT_FILE"] = ca_bundle_path
    env["REQUESTS_CA_BUNDLE"] = ca_bundle_path
    env["CURL_CA_BUNDLE"] = ca_bundle_path
    env["CURL_HOME"] = curl_home_path
    env["GIT_SSL_CAINFO"] = ca_bundle_path
    env["GIT_CONFIG_COUNT"] = "2"
    env["GIT_CONFIG_KEY_0"] = "http.proxySSLCAInfo"
    env["GIT_CONFIG_VALUE_0"] = ca_bundle_path
    env["GIT_CONFIG_KEY_1"] = "http.proxyAuthMethod"
    env["GIT_CONFIG_VALUE_1"] = "basic"
    env["NODE_EXTRA_CA_CERTS"] = ca_cert_path


def build_provision_proxy_ca_cmd(ca_pem: str) -> str:
    b64 = base64.b64encode((ca_pem.rstrip() + "\n").encode("utf-8")).decode("ascii")
    return (
        f"printf '%s' {shlex.quote(b64)} | base64 -d > {CONTAINER_PROXY_CA_PATH}.tmp "
        f"&& mv {CONTAINER_PROXY_CA_PATH}.tmp {CONTAINER_PROXY_CA_PATH} && "
        "sys=''; for p in /etc/ssl/certs/ca-certificates.crt /etc/pki/tls/certs/ca-bundle.crt "
        "/etc/ssl/cert.pem /etc/ssl/certs/ca-bundle.crt; do "
        '[ -r "$p" ] && sys="$p" && break; done; '
        f'if [ -n "$sys" ]; then {{ cat "$sys"; printf "\\n"; cat {CONTAINER_PROXY_CA_PATH}; }} > {CONTAINER_PROXY_CA_BUNDLE_PATH}.tmp; '
        f"else cp {CONTAINER_PROXY_CA_PATH} {CONTAINER_PROXY_CA_BUNDLE_PATH}.tmp; fi && "
        f"mv {CONTAINER_PROXY_CA_BUNDLE_PATH}.tmp {CONTAINER_PROXY_CA_BUNDLE_PATH} && "
        f"mkdir -p {CONTAINER_PROXY_CURL_HOME_PATH} && "
        f"printf 'proxy-cacert = %s\\n' {shlex.quote(CONTAINER_PROXY_CA_BUNDLE_PATH)} > {CONTAINER_PROXY_CURL_HOME_PATH}/.curlrc && "
        f"chmod 644 {CONTAINER_PROXY_CA_PATH} {CONTAINER_PROXY_CA_BUNDLE_PATH} {CONTAINER_PROXY_CURL_HOME_PATH}/.curlrc"
    )


def write_host_ca_bundle_files(ca_pem: str) -> tuple[Path, str, str, str]:
    tmp_dir = Path(tempfile.mkdtemp(prefix="aorg-proxy-ca-"))
    ca_path = tmp_dir / "proxy-ca.pem"
    bundle_path = tmp_dir / "proxy-ca-bundle.pem"
    normalized = ca_pem.rstrip() + "\n"
    ca_path.write_text(normalized, encoding="utf-8")

    sys_bundle: Path | None = None
    for cand in (
        "/etc/ssl/certs/ca-certificates.crt",
        "/etc/pki/tls/certs/ca-bundle.crt",
        "/etc/ssl/cert.pem",
        "/etc/ssl/certs/ca-bundle.crt",
    ):
        p = Path(cand)
        if p.is_file():
            sys_bundle = p
            break
    if sys_bundle is None:
        try:
            import certifi  # type: ignore[import-not-found]
            cp = Path(certifi.where())
            if cp.is_file():
                sys_bundle = cp
        except Exception:
            pass

    if sys_bundle is not None:
        sys_text = sys_bundle.read_text(encoding="utf-8", errors="replace").rstrip()
        bundle_path.write_text(sys_text + "\n" + normalized, encoding="utf-8")
    else:
        bundle_path.write_text(normalized, encoding="utf-8")
    (tmp_dir / ".curlrc").write_text(f"proxy-cacert = {bundle_path}\n", encoding="utf-8")
    return tmp_dir, str(ca_path), str(bundle_path), str(tmp_dir)


class ProxyCertificateAuthority:
    """Host-side Certificate Authority for SandboxEgressProxy.
    Keeps private keys strictly on the host (in-memory or 0700 host temp dir) and exports only
    the public CA certificate PEM to sandboxes. Uses `cryptography` if installed, falling back
    cleanly to the `openssl` CLI (compatible with both OpenSSL 1.1/3.x and macOS LibreSSL).
    """

    _MAX_CACHED_LEAF_CERTS = 512
    _RETIRED_GRACE_SEC = 60.0

    def __init__(
        self,
        *,
        ca_cert_pem: str,
        ca_cert_path: Path,
        ca_key_path: Path | None,
        work_dir: Path,
        crypto_ca_cert: Any = None,
        crypto_ca_key: Any = None,
        ca_not_after: datetime | None = None,
    ) -> None:
        self.ca_cert_pem = ca_cert_pem.rstrip() + "\n"
        self._ca_cert_path = ca_cert_path
        self._ca_key_path = ca_key_path
        self._work_dir = work_dir
        self._serial_path = work_dir / "ca.srl"
        self._crypto_ca_cert = crypto_ca_cert
        self._crypto_ca_key = crypto_ca_key
        self._ca_not_after = ca_not_after
        self._lock = threading.Lock()
        self._leaf_files: dict[str, tuple[str, str, datetime]] = {}
        self._retired_files: list[tuple[float, str, str]] = []
        self._seq = 0
        self._closed = False

    @classmethod
    def create_ephemeral(cls, common_name: str = "AutoOrg Sandbox Egress CA") -> ProxyCertificateAuthority:
        work_dir = Path(tempfile.mkdtemp(prefix="aorg-egress-ca-"))
        try:
            os.chmod(work_dir, 0o700)
        except OSError:
            pass
        ca_cert_path = work_dir / "ca-cert.pem"
        ca_key_path = work_dir / "ca-key.pem"

        try:
            from cryptography import x509  # type: ignore[import-not-found]
            from cryptography.hazmat.primitives import hashes, serialization  # type: ignore[import-not-found]
            from cryptography.hazmat.primitives.asymmetric import ec  # type: ignore[import-not-found]
            from cryptography.x509.oid import NameOID  # type: ignore[import-not-found]

            ca_key = ec.generate_private_key(ec.SECP256R1())
            subject = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, common_name)])
            now = datetime.now(timezone.utc)
            ski = x509.SubjectKeyIdentifier.from_public_key(ca_key.public_key())
            ca_cert = (
                x509.CertificateBuilder()
                .subject_name(subject)
                .issuer_name(subject)
                .public_key(ca_key.public_key())
                .serial_number(x509.random_serial_number())
                .not_valid_before(now - timedelta(minutes=5))
                .not_valid_after(now + timedelta(days=30))
                .add_extension(x509.BasicConstraints(ca=True, path_length=0), critical=True)
                .add_extension(
                    x509.KeyUsage(
                        digital_signature=False, content_commitment=False, key_encipherment=False,
                        data_encipherment=False, key_agreement=False, key_cert_sign=True,
                        crl_sign=True, encipher_only=False, decipher_only=False,
                    ),
                    critical=True,
                )
                .add_extension(ski, critical=False)
                .add_extension(x509.AuthorityKeyIdentifier.from_issuer_subject_key_identifier(ski), critical=False)
                .sign(ca_key, hashes.SHA256())
            )
            cert_pem = ca_cert.public_bytes(serialization.Encoding.PEM).decode("ascii")
            ca_cert_path.write_text(cert_pem, encoding="utf-8")
            return cls(
                ca_cert_pem=cert_pem,
                ca_cert_path=ca_cert_path,
                ca_key_path=None,
                work_dir=work_dir,
                crypto_ca_cert=ca_cert,
                crypto_ca_key=ca_key,
                ca_not_after=now + timedelta(days=30),
            )
        except ImportError:
            pass
        except Exception:
            shutil.rmtree(work_dir, ignore_errors=True)
            raise

        openssl = shutil.which("openssl")
        if not openssl:
            shutil.rmtree(work_dir, ignore_errors=True)
            raise SandboxError(
                "PROVIDER_ERROR",
                "proxy_tls / proxy_tls_intercept requires either the 'cryptography' Python package or the 'openssl' CLI.",
            )

        cnf_path = work_dir / "ca.cnf"
        cnf_path.write_text(
            "[req]\n"
            "distinguished_name = dn\n"
            "prompt = no\n"
            "x509_extensions = v3_ca\n"
            "[dn]\n"
            f"CN = {common_name}\n"
            "[v3_ca]\n"
            "basicConstraints = critical,CA:TRUE,pathlen:0\n"
            "keyUsage = critical,keyCertSign,cRLSign\n"
            "subjectKeyIdentifier = hash\n"
            "authorityKeyIdentifier = keyid:always\n",
            encoding="utf-8",
        )
        try:
            subprocess.run(
                [openssl, "ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", str(ca_key_path)],
                check=True, capture_output=True, text=True,
            )
            try:
                os.chmod(ca_key_path, 0o600)
            except OSError:
                pass
            subprocess.run(
                [
                    openssl, "req", "-new", "-x509",
                    "-key", str(ca_key_path),
                    "-out", str(ca_cert_path),
                    "-days", "30", "-sha256",
                    "-config", str(cnf_path),
                    "-extensions", "v3_ca",
                ],
                check=True, capture_output=True, text=True,
            )
            cert_pem = ca_cert_path.read_text(encoding="utf-8")
            return cls(
                ca_cert_pem=cert_pem,
                ca_cert_path=ca_cert_path,
                ca_key_path=ca_key_path,
                work_dir=work_dir,
                ca_not_after=datetime.now(timezone.utc) + timedelta(days=30),
            )
        except Exception as exc:
            shutil.rmtree(work_dir, ignore_errors=True)
            raise SandboxError("PROVIDER_ERROR", f"Failed to generate ephemeral egress proxy CA: {exc}") from exc

    @classmethod
    def load_from_pem_files(cls, cert_path: str | Path, key_path: str | Path) -> ProxyCertificateAuthority:
        cp = Path(cert_path)
        kp = Path(key_path)
        if not cp.is_file():
            raise SandboxError("PROVIDER_ERROR", f"Configured [sandboxes].proxy_ca_cert '{cp}' does not exist.")
        if not kp.is_file():
            raise SandboxError("PROVIDER_ERROR", f"Configured [sandboxes].proxy_ca_key '{kp}' does not exist.")

        cert_pem = cp.read_text(encoding="utf-8")
        key_pem = kp.read_text(encoding="utf-8")
        # Validate cert + key pair via stdlib ssl
        try:
            test_ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            test_ctx.load_cert_chain(certfile=str(cp), keyfile=str(kp))
        except Exception as exc:
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Failed to load [sandboxes].proxy_ca_cert/proxy_ca_key: {exc}",
            ) from exc

        crypto_ca_cert = None
        crypto_ca_key = None
        ca_not_after: datetime | None = None
        try:
            from cryptography import x509  # type: ignore[import-not-found]
            from cryptography.hazmat.primitives import serialization  # type: ignore[import-not-found]

            crypto_ca_cert = x509.load_pem_x509_certificate(cert_pem.encode("utf-8"))
            crypto_ca_key = serialization.load_pem_private_key(key_pem.encode("utf-8"), password=None)
            try:
                bc = crypto_ca_cert.extensions.get_extension_for_class(x509.BasicConstraints).value
                if not bc.ca:
                    raise SandboxError(
                        "PROVIDER_ERROR",
                        f"Configured [sandboxes].proxy_ca_cert '{cp}' is not a CA certificate (BasicConstraints CA=true is required).",
                    )
            except x509.ExtensionNotFound as exc:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Configured [sandboxes].proxy_ca_cert '{cp}' is not a CA certificate (missing BasicConstraints CA=true).",
                ) from exc
            ca_not_before = getattr(crypto_ca_cert, "not_valid_before_utc", None) or crypto_ca_cert.not_valid_before.replace(tzinfo=timezone.utc)
            ca_not_after = getattr(crypto_ca_cert, "not_valid_after_utc", None) or crypto_ca_cert.not_valid_after.replace(tzinfo=timezone.utc)
            if ca_not_after <= datetime.now(timezone.utc):
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Configured [sandboxes].proxy_ca_cert '{cp}' has expired (NotAfter={ca_not_after.isoformat()}).",
                )
        except ImportError:
            openssl = shutil.which("openssl")
            if not openssl:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    "proxy_tls / proxy_tls_intercept requires either the 'cryptography' Python package or the 'openssl' CLI.",
                )
            chk = subprocess.run(
                [openssl, "x509", "-in", str(cp), "-noout", "-text", "-checkend", "0"],
                capture_output=True, text=True, check=False,
            )
            if chk.returncode != 0:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Configured [sandboxes].proxy_ca_cert '{cp}' has expired or could not be parsed by openssl.",
                )
            if "CA:TRUE" not in chk.stdout:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Configured [sandboxes].proxy_ca_cert '{cp}' is not a CA certificate (BasicConstraints CA=true is required).",
                )

        work_dir = Path(tempfile.mkdtemp(prefix="aorg-egress-ca-"))
        try:
            os.chmod(work_dir, 0o700)
        except OSError:
            pass
        copied_cert = work_dir / "ca-cert.pem"
        copied_cert.write_text(cert_pem, encoding="utf-8")
        copied_key: Path | None = None
        if crypto_ca_key is None:
            copied_key = work_dir / "ca-key.pem"
            copied_key.write_text(key_pem, encoding="utf-8")
            try:
                os.chmod(copied_key, 0o600)
            except OSError:
                pass
        return cls(
            ca_cert_pem=cert_pem,
            ca_cert_path=copied_cert,
            ca_key_path=copied_key,
            work_dir=work_dir,
            crypto_ca_cert=crypto_ca_cert,
            crypto_ca_key=crypto_ca_key,
            ca_not_after=ca_not_after,
        )

    def _sweep_retired_locked(self) -> None:
        cutoff = time.monotonic() - self._RETIRED_GRACE_SEC
        keep: list[tuple[float, str, str]] = []
        for ts, cert_p, key_p in self._retired_files:
            if ts <= cutoff:
                for p in (cert_p, key_p):
                    try:
                        os.unlink(p)
                    except OSError:
                        pass
            else:
                keep.append((ts, cert_p, key_p))
        self._retired_files = keep

    def get_or_create_leaf_files(self, host: str, extra_sans: list[str] | None = None) -> tuple[str, str, datetime]:
        normalized = normalize_tls_host(host)
        if not is_valid_tls_host(normalized):
            raise SandboxError("PROVIDER_ERROR", f"Cannot mint TLS server certificate for invalid host '{host}'.")
        san_set = {normalized}
        for s in extra_sans or []:
            clean = normalize_tls_host(s)
            if is_valid_tls_host(clean):
                san_set.add(clean)
        sans = sorted(san_set)
        cache_key = "|".join(sans)
        now = datetime.now(timezone.utc)

        with self._lock:
            if self._closed:
                raise SandboxError("PROVIDER_ERROR", "ProxyCertificateAuthority has been closed.")
            existing = self._leaf_files.get(cache_key)
            if existing is not None and existing[2] > now + timedelta(minutes=5):
                return existing
            self._sweep_retired_locked()
            if existing is not None:
                old = self._leaf_files.pop(cache_key)
                self._retired_files.append((time.monotonic(), old[0], old[1]))
            if len(self._leaf_files) >= self._MAX_CACHED_LEAF_CERTS:
                oldest_key = next(iter(self._leaf_files))
                old_cert, old_key, _ = self._leaf_files.pop(oldest_key)
                self._retired_files.append((time.monotonic(), old_cert, old_key))
            self._seq += 1
            idx = self._seq
            cert_file = self._work_dir / f"leaf-{idx}.pem"
            key_file = self._work_dir / f"leaf-{idx}-key.pem"
            not_after = self._mint_leaf(normalized, sans, cert_file, key_file)
            entry = (str(cert_file), str(key_file), not_after)
            self._leaf_files[cache_key] = entry
            return entry

    def create_server_ssl_context(self, host: str, extra_sans: list[str] | None = None) -> tuple[ssl.SSLContext, datetime]:
        cert_file, key_file, not_after = self.get_or_create_leaf_files(host, extra_sans=extra_sans)
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.minimum_version = ssl.TLSVersion.TLSv1_2
        ctx.load_cert_chain(certfile=cert_file, keyfile=key_file)
        return ctx, not_after

    def _mint_leaf(self, primary_host: str, sans: list[str], cert_file: Path, key_file: Path) -> datetime:
        now = datetime.now(timezone.utc)
        not_before = now - timedelta(minutes=5)
        if self._crypto_ca_cert is not None:
            ca_nb = getattr(self._crypto_ca_cert, "not_valid_before_utc", None) or self._crypto_ca_cert.not_valid_before.replace(tzinfo=timezone.utc)
            if not_before < ca_nb:
                not_before = ca_nb
        not_after = now + timedelta(days=7)
        if self._ca_not_after is not None and not_after > self._ca_not_after:
            not_after = self._ca_not_after
        if not_after <= not_before:
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Proxy CA certificate has expired or expires too soon (NotAfter={not_after.isoformat()}); cannot mint leaf certificate.",
            )

        if self._crypto_ca_cert is not None and self._crypto_ca_key is not None:
            from cryptography import x509  # type: ignore[import-not-found]
            from cryptography.hazmat.primitives import hashes, serialization  # type: ignore[import-not-found]
            from cryptography.hazmat.primitives.asymmetric import ec  # type: ignore[import-not-found]
            from cryptography.x509.oid import ExtendedKeyUsageOID, NameOID  # type: ignore[import-not-found]

            leaf_key = ec.generate_private_key(ec.SECP256R1())
            cn = primary_host[:64]
            san_entries: list[Any] = []
            for entry in sans:
                try:
                    san_entries.append(x509.IPAddress(ipaddress.ip_address(entry)))
                except ValueError:
                    san_entries.append(x509.DNSName(entry))
            ski = x509.SubjectKeyIdentifier.from_public_key(leaf_key.public_key())
            try:
                ca_ski = self._crypto_ca_cert.extensions.get_extension_for_class(x509.SubjectKeyIdentifier).value
                aki = x509.AuthorityKeyIdentifier.from_issuer_subject_key_identifier(ca_ski)
            except x509.ExtensionNotFound:
                aki = x509.AuthorityKeyIdentifier.from_issuer_public_key(self._crypto_ca_cert.public_key())
            leaf_cert = (
                x509.CertificateBuilder()
                .subject_name(x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, cn)]))
                .issuer_name(self._crypto_ca_cert.subject)
                .public_key(leaf_key.public_key())
                .serial_number(x509.random_serial_number())
                .not_valid_before(not_before)
                .not_valid_after(not_after)
                .add_extension(x509.BasicConstraints(ca=False, path_length=None), critical=True)
                .add_extension(
                    x509.KeyUsage(
                        digital_signature=True, content_commitment=False, key_encipherment=True,
                        data_encipherment=False, key_agreement=False, key_cert_sign=False,
                        crl_sign=False, encipher_only=False, decipher_only=False,
                    ),
                    critical=True,
                )
                .add_extension(x509.ExtendedKeyUsage([ExtendedKeyUsageOID.SERVER_AUTH]), critical=False)
                .add_extension(ski, critical=False)
                .add_extension(aki, critical=False)
                .add_extension(x509.SubjectAlternativeName(san_entries), critical=False)
                .sign(self._crypto_ca_key, hashes.SHA256())
            )
            cert_file.write_bytes(leaf_cert.public_bytes(serialization.Encoding.PEM))
            key_file.write_bytes(
                leaf_key.private_bytes(
                    serialization.Encoding.PEM,
                    serialization.PrivateFormat.PKCS8,
                    serialization.NoEncryption(),
                )
            )
            try:
                os.chmod(key_file, 0o600)
            except OSError:
                pass
            return not_after

        openssl = shutil.which("openssl")
        if not openssl or self._ca_key_path is None:
            raise SandboxError("PROVIDER_ERROR", "openssl CLI not found for minting TLS leaf certificate.")

        san_items: list[str] = []
        for entry in sans:
            if not is_valid_tls_host(entry):
                raise SandboxError("PROVIDER_ERROR", f"Invalid SAN host '{entry}'.")
            try:
                ipaddress.ip_address(entry)
                san_items.append(f"IP:{entry}")
            except ValueError:
                san_items.append(f"DNS:{entry}")
        csr_file = cert_file.with_suffix(".csr")
        req_cnf = cert_file.with_suffix(".req.cnf")
        ext_cnf = cert_file.with_suffix(".ext.cnf")
        req_cnf.write_text(
            "[req]\n"
            "distinguished_name = dn\n"
            "prompt = no\n"
            "[dn]\n"
            f"CN = {primary_host[:64]}\n",
            encoding="utf-8",
        )
        ext_cnf.write_text(
            "[v3_leaf]\n"
            "basicConstraints = critical,CA:FALSE\n"
            "keyUsage = critical,digitalSignature,keyEncipherment\n"
            "extendedKeyUsage = serverAuth\n"
            "subjectKeyIdentifier = hash\n"
            "authorityKeyIdentifier = keyid,issuer\n"
            f"subjectAltName = {','.join(san_items)}\n",
            encoding="utf-8",
        )
        try:
            subprocess.run(
                [openssl, "ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", str(key_file)],
                check=True, capture_output=True, text=True,
            )
            try:
                os.chmod(key_file, 0o600)
            except OSError:
                pass
            subprocess.run(
                [openssl, "req", "-new", "-key", str(key_file), "-out", str(csr_file), "-config", str(req_cnf)],
                check=True, capture_output=True, text=True,
            )
            subprocess.run(
                [
                    openssl, "x509", "-req",
                    "-in", str(csr_file),
                    "-CA", str(self._ca_cert_path),
                    "-CAkey", str(self._ca_key_path),
                    "-CAcreateserial", "-CAserial", str(self._serial_path),
                    "-out", str(cert_file),
                    "-days", "7", "-sha256",
                    "-extfile", str(ext_cnf),
                    "-extensions", "v3_leaf",
                ],
                check=True, capture_output=True, text=True,
            )
            return not_after
        finally:
            for tmp in (csr_file, req_cnf, ext_cnf):
                try:
                    tmp.unlink(missing_ok=True)
                except OSError:
                    pass

    def close(self) -> None:
        with self._lock:
            self._closed = True
            self._leaf_files.clear()
        shutil.rmtree(self._work_dir, ignore_errors=True)


class _SslBioStream:
    """MemoryBIO-backed TLS server stream layered over any raw socket or outer SSLSocket."""

    def __init__(self, transport_sock: socket.socket, ssl_ctx: ssl.SSLContext) -> None:
        self._sock = transport_sock
        self._in_bio = ssl.MemoryBIO()
        self._out_bio = ssl.MemoryBIO()
        self._ssl = ssl_ctx.wrap_bio(self._in_bio, self._out_bio, server_side=True)

    def _flush_out(self) -> None:
        data = self._out_bio.read()
        if data:
            self._sock.sendall(data)

    def _feed_in(self) -> bool:
        chunk = self._sock.recv(16384)
        if not chunk:
            self._in_bio.write_eof()
            return False
        self._in_bio.write(chunk)
        return True

    def do_handshake(self) -> None:
        while True:
            try:
                self._ssl.do_handshake()
                self._flush_out()
                return
            except ssl.SSLWantReadError:
                self._flush_out()
                if not self._feed_in():
                    raise EOFError("Client closed connection during TLS handshake.")
            except ssl.SSLWantWriteError:
                self._flush_out()
            except Exception:
                try:
                    self._flush_out()
                except Exception:
                    pass
                raise

    def recv(self, n: int = 16384) -> bytes:
        while True:
            try:
                data = self._ssl.read(n)
                self._flush_out()
                return data
            except ssl.SSLWantReadError:
                self._flush_out()
                if not self._feed_in():
                    return b""
            except ssl.SSLWantWriteError:
                self._flush_out()
            except ssl.SSLZeroReturnError:
                return b""

    def sendall(self, data: bytes) -> None:
        view = memoryview(data)
        sent = 0
        while sent < len(view):
            try:
                n = self._ssl.write(view[sent:])
                sent += n
                self._flush_out()
            except ssl.SSLWantWriteError:
                self._flush_out()
            except ssl.SSLWantReadError:
                self._flush_out()
                if not self._feed_in():
                    raise EOFError("Client closed connection during TLS write.")

    def shutdown(self) -> None:
        try:
            self._ssl.unwrap()
        except Exception:
            pass
        try:
            self._flush_out()
        except Exception:
            pass


def _read_http_request_from_bio(
    stream: _SslBioStream,
    *,
    max_body_bytes: int = MAX_PROXY_BODY_BYTES,
) -> tuple[tuple[str, str, dict[str, str], bytes] | None, int | None, str | None]:
    buf = bytearray()
    header_end = -1
    while header_end < 0 and len(buf) < 65536:
        chunk = stream.recv(4096)
        if not chunk:
            return (None, None, None) if not buf else (None, 400, "Incomplete HTTP request")
        buf.extend(chunk)
        header_end = buf.find(b"\r\n\r\n")
    if header_end < 0:
        return None, 431, "Request Header Fields Too Large"

    lines = buf[:header_end].decode("latin-1").split("\r\n")
    if not lines:
        return None, 400, "Bad Request"
    req_parts = lines[0].split(" ", 2)
    if len(req_parts) < 2:
        return None, 400, "Bad Request"
    method, target = req_parts[0], req_parts[1]
    headers: dict[str, str] = {}
    hdr_lower: dict[str, str] = {}
    for line in lines[1:]:
        sep = line.find(":")
        if sep > 0:
            hk = line[:sep].strip()
            hv = line[sep + 1 :].strip()
            kl = hk.lower()
            if kl in hdr_lower:
                if kl == "host":
                    return None, 400, "Duplicate Host header"
                if kl == "content-length" and hdr_lower[kl] != hv:
                    return None, 400, "Conflicting Content-Length headers"
            headers[hk] = hv
            hdr_lower[kl] = hv

    is_chunked = "chunked" in hdr_lower.get("transfer-encoding", "").lower()
    cl = 0
    if not is_chunked:
        raw_cl = hdr_lower.get("content-length")
        if raw_cl is not None:
            try:
                cl = int(raw_cl.strip())
            except ValueError:
                return None, 400, "Invalid Content-Length header"
            if cl < 0:
                return None, 400, "Invalid negative Content-Length header"
            if cl > max_body_bytes:
                return None, 413, f"Payload Too Large (max {max_body_bytes} bytes)"

    # Only emit 100 Continue AFTER header and Content-Length limit validation succeeds.
    if "100-continue" in hdr_lower.get("expect", "").lower():
        stream.sendall(b"HTTP/1.1 100 Continue\r\n\r\n")

    offset = header_end + 4
    if is_chunked:
        decoded = bytearray()
        while True:
            while True:
                crlf = buf.find(b"\r\n", offset)
                if crlf >= 0:
                    break
                if len(buf) - offset > 8192:
                    return None, 400, "Malformed chunked transfer encoding"
                more = stream.recv(8192)
                if not more:
                    return None, 400, "Unexpected EOF in chunked transfer encoding"
                buf.extend(more)
            size_str = buf[offset:crlf].decode("ascii", errors="replace").split(";", 1)[0].strip()
            try:
                chunk_sz = int(size_str, 16)
            except ValueError:
                return None, 400, "Invalid chunk size"
            if chunk_sz < 0:
                return None, 400, "Invalid chunk size"
            offset = crlf + 2
            if chunk_sz == 0:
                return (method, target, headers, bytes(decoded)), None, None
            if len(decoded) + chunk_sz > max_body_bytes:
                return None, 413, f"Payload Too Large (max {max_body_bytes} bytes)"
            while len(buf) - offset < chunk_sz + 2:
                more = stream.recv(16384)
                if not more:
                    return None, 400, "Unexpected EOF in chunked body"
                buf.extend(more)
            decoded.extend(buf[offset : offset + chunk_sz])
            offset += chunk_sz + 2
            if offset > 0:
                del buf[:offset]
                offset = 0

    body = bytearray(buf[offset : offset + cl])
    while len(body) < cl:
        more = stream.recv(min(16384, cl - len(body)))
        if not more:
            return None, 400, "Unexpected EOF while reading request body"
        body.extend(more)
    return (method, target, headers, bytes(body)), None, None


def _write_bio_text_response(stream: _SslBioStream, status: int, reason: str, body: str) -> None:
    data = body.encode("utf-8")
    head = (
        f"HTTP/1.1 {status} {reason}\r\n"
        f"Content-Type: text/plain; charset=utf-8\r\n"
        f"Content-Length: {len(data)}\r\n"
        f"Connection: close\r\n\r\n"
    ).encode("ascii")
    stream.sendall(head + data)


def _format_url_host(host: str) -> str:
    trimmed = host.strip()
    if ":" in trimmed and not trimmed.startswith("["):
        return f"[{trimmed}]"
    return trimmed


def parse_http_proxy_url(raw_url: str, option_name: str = "proxy_public_url") -> SplitResult:
    cleaned = (raw_url or "").strip()
    parsed = urlsplit(cleaned)
    try:
        _ = parsed.port
    except ValueError as exc:
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Invalid [sandboxes].{option_name} '{raw_url}': expected an absolute http:// or https:// URL with a valid port.",
        ) from exc
    if parsed.scheme.lower() not in ("http", "https") or not parsed.hostname:
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Invalid [sandboxes].{option_name} '{raw_url}': expected an absolute http:// or https:// URL with a host.",
        )
    return parsed


def has_url_userinfo(raw_url: str | None) -> bool:
    if not raw_url or not raw_url.strip():
        return False
    parsed = urlsplit(raw_url.strip())
    return parsed.username is not None or parsed.password is not None


def is_loopback_or_unspecified_host(host: str | None) -> bool:
    if not host or not host.strip():
        return True
    clean = host.strip().strip("[]").rstrip(".")
    if not clean or clean.lower() == "localhost":
        return True
    try:
        ip = ipaddress.ip_address(clean)
        if isinstance(ip, ipaddress.IPv6Address) and ip.ipv4_mapped is not None:
            ip = ip.ipv4_mapped
        return ip.is_loopback or ip.is_unspecified
    except ValueError:
        return False


def get_configured_cloud_firewall_hosts(cfg: dict[str, Any], profile_cfg: dict[str, Any]) -> list[str]:
    hosts: list[str] = []
    seen: set[str] = set()
    primary = get_configured_cloud_proxy_host(cfg)
    if primary:
        hosts.append(primary)
        seen.add(primary.lower())
    if profile_cfg.get("credentials"):
        raw_proxy_host = str(cfg.get("proxy_host") or "").strip().strip("[]")
        if raw_proxy_host and not is_loopback_or_unspecified_host(raw_proxy_host) and raw_proxy_host.lower() not in seen:
            hosts.append(raw_proxy_host)
            seen.add(raw_proxy_host.lower())
    return hosts


def resolve_proxy_ipv4_cidrs_for_hosts(
    hosts: list[str],
    backend: str,
    *,
    max_entries: int | None = None,
    resolver: Callable[[str], list[str]] | None = None,
) -> list[str]:
    combined: set[str] = set()
    for host in hosts:
        for cidr in resolve_proxy_ipv4_cidrs(host, backend, max_entries=None, resolver=resolver):
            combined.add(cidr)
    ordered = sorted(combined)
    if max_entries is not None and len(ordered) > max_entries:
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Cloud sandbox backend '{backend}' resolved {len(ordered)} IPv4 addresses across configured proxy/gateway hosts, exceeding the provider allow-list limit of {max_entries} CIDR entries.",
        )
    return ordered


def has_cloud_identity(profile_cfg: dict[str, Any]) -> bool:
    cid = profile_cfg.get("cloud_identity")
    return isinstance(cid, dict) and bool(
        cid.get("aws_role_arn") or cid.get("azure_managed_identity_client_id") or cid.get("gcp_service_account")
    )


def compute_runtime_policy_hash(profile_cfg: dict[str, Any]) -> str:
    import hashlib
    parts = [f"v1|eg={str(profile_cfg.get('egress', 'deny_all')).strip().lower()}"]
    ah = sorted(str(h).strip().lower() for h in (profile_cfg.get("allowed_hosts") or []) if str(h).strip())
    if ah:
        parts.append("|ah=" + ",".join(ah))
    creds = []
    for c in profile_cfg.get("credentials") or []:
        if not isinstance(c, dict):
            continue
        hosts = ",".join(sorted(str(h).strip().lower() for h in (c.get("hosts") or []) if str(h).strip()))
        creds.append(
            f"{str(c.get('name') or '').strip().lower()}|{hosts}|"
            f"{str(c.get('header') or 'Authorization').strip().lower()}|"
            f"{str(c.get('scheme') if c.get('scheme') is not None else 'Bearer').strip()}|"
            f"{str(c.get('secret_env') or '').strip()}"
        )
    if creds:
        parts.append("|creds=" + ";".join(sorted(creds)))
    cid = profile_cfg.get("cloud_identity")
    if isinstance(cid, dict):
        parts.append(
            f"|cid={str(cid.get('aws_role_arn') or '').strip()}|"
            f"{str(cid.get('aws_region') or '').strip()}|"
            f"{str(cid.get('azure_managed_identity_client_id') or '').strip()}|"
            f"{str(cid.get('gcp_service_account') or '').strip()}|"
            f"{int(cid.get('token_ttl_sec') or 600)}"
        )
    return hashlib.sha256("".join(parts).encode("utf-8")).hexdigest()[:24]


def compute_network_policy_hash(
    backend: str,
    egress: str,
    allow_list: list[str],
    deny_list: list[str],
) -> str:
    import hashlib
    allow_str = ",".join(sorted(allow_list, key=str.lower))
    deny_str = ",".join(sorted(deny_list, key=str.lower))
    raw = f"v1|backend={backend.strip().lower()}|egress={egress.strip().lower()}|allow={allow_str}|deny={deny_str}"
    return hashlib.sha256(raw.encode("utf-8")).hexdigest()[:24]


def get_configured_cloud_proxy_host(cfg: dict[str, Any]) -> str | None:
    proxy_public_url = str(cfg.get("proxy_public_url") or "").strip()
    if proxy_public_url:
        return (parse_http_proxy_url(proxy_public_url, "proxy_public_url").hostname or "").strip("[]") or None
    external_proxy_url = str(cfg.get("external_proxy_url") or "").strip()
    if external_proxy_url:
        return (parse_http_proxy_url(external_proxy_url, "external_proxy_url").hostname or "").strip("[]") or None
    proxy_host = str(cfg.get("proxy_host") or "").strip()
    if proxy_host:
        return proxy_host.strip("[]") or None
    return None


def _format_authority(parsed: SplitResult) -> str:
    scheme = parsed.scheme.lower()
    host = _format_url_host(parsed.hostname or "")
    port = parsed.port
    default_port = 80 if scheme == "http" else 443
    if port is None or port == default_port:
        return host
    return f"{host}:{port}"


def build_authenticated_proxy_url(base_url: str, token: str, option_name: str = "proxy_public_url") -> str:
    parsed = parse_http_proxy_url(base_url, option_name)
    scheme = parsed.scheme.lower()
    authority = _format_authority(parsed)
    if "@" in parsed.netloc:
        userinfo = parsed.netloc.rsplit("@", 1)[0]
        if userinfo:
            return f"{scheme}://{userinfo}@{authority}"
    return f"{scheme}://aorg:{quote(token, safe='')}@{authority}"


def build_gateway_url_from_base(base_url: str, rule_name: str, option_name: str = "proxy_public_url") -> str:
    parsed = parse_http_proxy_url(base_url, option_name)
    scheme = parsed.scheme.lower()
    authority = _format_authority(parsed)
    base_path = (parsed.path or "").rstrip("/")
    return f"{scheme}://{authority}{base_path}/_aorg_gateway/{quote(rule_name, safe='')}"


def extract_built_in_proxy_lease_token(hooks: SandboxRuntimeHooks | None) -> str | None:
    if hooks is None:
        return None
    for key in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"):
        raw = hooks.container_env.get(key)
        if not raw:
            continue
        parsed = urlsplit(raw)
        if parsed.username == "aorg" and parsed.password:
            return unquote(parsed.password)
    return None


def resolve_effective_external_proxy_url(
    cfg: dict[str, Any],
    profile_cfg: dict[str, Any],
    hooks: SandboxRuntimeHooks | None,
) -> str | None:
    if str(profile_cfg.get("egress", "deny_all")).strip().lower() == "deny_all":
        return None

    proxy_public_url = str(cfg.get("proxy_public_url") or "").strip()
    if proxy_public_url:
        token = extract_built_in_proxy_lease_token(hooks)
        return (
            build_authenticated_proxy_url(proxy_public_url, token, "proxy_public_url")
            if token
            else None
        )

    ext_proxy = str(cfg.get("external_proxy_url") or "").strip()
    if not ext_proxy:
        return None

    if not has_url_userinfo(ext_proxy):
        token = extract_built_in_proxy_lease_token(hooks)
        if token:
            return build_authenticated_proxy_url(ext_proxy, token, "external_proxy_url")
    return ext_proxy


def resolve_proxy_ipv4_cidrs(
    host: str,
    backend: str,
    *,
    max_entries: int | None = None,
    resolver: Callable[[str], list[str]] | None = None,
) -> list[str]:
    clean = host.strip().strip("[]")
    if is_loopback_or_unspecified_host(clean):
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Cloud sandbox backend '{backend}' cannot add loopback/unspecified proxy host '{host}' to provider egress firewall rules.",
        )

    ipv4_set: set[str] = set()
    try:
        literal = ipaddress.ip_address(clean)
    except ValueError:
        literal = None

    if literal is not None:
        if isinstance(literal, ipaddress.IPv6Address) and literal.ipv4_mapped is not None:
            literal = literal.ipv4_mapped
        if not isinstance(literal, ipaddress.IPv4Address):
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Cloud sandbox backend '{backend}' egress firewall rules require an IPv4 address for proxy host '{host}' (IPv6-only literals are not supported by provider CIDR allow-lists).",
            )
        ipv4_set.add(f"{literal}/32")
    else:
        try:
            if resolver is not None:
                raw_addrs = resolver(clean)
            else:
                infos = socket.getaddrinfo(clean, None, socket.AF_INET, socket.SOCK_STREAM)
                raw_addrs = [str(info[4][0]) for info in infos]
        except Exception as exc:
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Cloud sandbox backend '{backend}' failed to resolve proxy host '{host}' for egress firewall rules: {exc}",
            ) from exc

        for raw in raw_addrs:
            try:
                addr = ipaddress.ip_address(raw.strip())
            except ValueError:
                continue
            if isinstance(addr, ipaddress.IPv6Address) and addr.ipv4_mapped is not None:
                addr = addr.ipv4_mapped
            if not isinstance(addr, ipaddress.IPv4Address):
                continue
            if addr.is_loopback or addr.is_unspecified:
                continue
            ipv4_set.add(f"{addr}/32")

    if not ipv4_set:
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Cloud sandbox backend '{backend}' could not resolve any routable IPv4 address for proxy host '{host}' required by egress firewall rules.",
        )

    ordered = sorted(ipv4_set)
    if max_entries is not None and len(ordered) > max_entries:
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Cloud sandbox backend '{backend}' resolved {len(ordered)} IPv4 addresses for proxy host '{host}', exceeding the provider allow-list limit of {max_entries} CIDR entries. Configure a static proxy IP or dedicated hostname.",
        )
    return ordered


def extract_provider_error_message(response_body: str | None) -> str:
    if not response_body or not response_body.strip():
        return ""
    trimmed = response_body.strip()
    if trimmed.startswith("{"):
        try:
            doc = json.loads(trimmed)
            if isinstance(doc, dict):
                for key in ("message", "error", "detail"):
                    val = doc.get(key)
                    if isinstance(val, str) and val.strip():
                        return val.strip()
                    if isinstance(val, dict) and isinstance(val.get("message"), str) and val["message"].strip():
                        return val["message"].strip()
        except Exception:
            pass
    return trimmed[:400] + ("..." if len(trimmed) > 400 else "")


class _NoRedirectHandler(HTTPRedirectHandler):
    """Never follow 3xx redirects inside the host proxy (prevents SSRF / allowlist bypass / secret leaks)."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: ANN001, ANN201
        return None


_NO_REDIRECT_OPENER = build_opener(_NoRedirectHandler)


def _parse_connect_authority_detail(authority: str) -> tuple[str, int, bool] | None:
    s = (authority or "").strip()
    if not s:
        return None
    if s.startswith("["):
        close = s.find("]")
        if close <= 1:
            return None
        host = s[1:close]
        if not is_valid_tls_host(host):
            return None
        rest = s[close + 1 :]
        if not rest:
            return host, 443, False
        if not rest.startswith(":"):
            return None
        try:
            port = int(rest[1:])
        except ValueError:
            return None
        return (host, port, True) if 1 <= port <= 65535 else None
    if s.count(":") == 1:
        host, port_s = s.split(":", 1)
        if not is_valid_tls_host(host):
            return None
        try:
            port = int(port_s)
        except ValueError:
            return None
        return (host, port, True) if 1 <= port <= 65535 else None
    if not is_valid_tls_host(s):
        return None
    return s, 443, False


def parse_connect_authority(authority: str) -> tuple[str, int] | None:
    detail = _parse_connect_authority_detail(authority)
    return (detail[0], detail[1]) if detail is not None else None


@dataclass
class EgressProxyLease:
    token: str
    agent_name: str
    thread_key: str
    profile_cfg: dict[str, Any]


def host_matches(pattern: str, host: str, port: int) -> bool:
    pat = pattern.strip().lower()
    if not pat:
        return False
    h = host.strip().lower()
    if pat in (h, f"{h}:{port}"):
        return True
    if pat.startswith("*."):
        suffix = pat[1:]
        return h.endswith(suffix) and len(h) > len(suffix)
    return False


def is_host_allowed(profile_cfg: dict[str, Any], host: str, port: int) -> bool:
    policy = str(profile_cfg.get("egress", "deny_all")).strip().lower()
    if policy == "allow_all":
        return True
    if policy == "deny_all":
        return False
    candidates: list[str] = list(profile_cfg.get("allowed_hosts") or [])
    for cred in profile_cfg.get("credentials") or []:
        if isinstance(cred, dict):
            candidates.extend(cred.get("hosts") or [])
    return any(host_matches(str(p), host, port) for p in candidates)


def find_credential_rule(profile_cfg: dict[str, Any], host: str, port: int) -> dict[str, Any] | None:
    for cred in profile_cfg.get("credentials") or []:
        if not isinstance(cred, dict):
            continue
        for pat in cred.get("hosts") or []:
            if host_matches(str(pat), host, port):
                return cred
    return None


def _resolve_secret(rule: dict[str, Any]) -> str | None:
    env_name = str(rule.get("secret_env") or "").strip()
    if env_name:
        val = os.environ.get(env_name)
        if val:
            return val
    raw = rule.get("secret_value")
    return str(raw) if raw else None


def scrub_credential_secrets(text: str, profile_cfg: dict[str, Any] | None) -> str:
    if not text or not isinstance(profile_cfg, dict):
        return text
    creds = profile_cfg.get("credentials") or []
    if not creds:
        return text
    secrets_set: set[str] = set()
    for rule in creds:
        if not isinstance(rule, dict):
            continue
        secret = _resolve_secret(rule)
        if not secret or len(secret) < 4:
            continue
        secrets_set.add(secret)
        raw_scheme = rule.get("scheme")
        scheme = "Bearer" if raw_scheme is None else str(raw_scheme).strip()
        if scheme.lower().startswith("basic:"):
            user = scheme[6:]
            encoded = base64.b64encode(f"{user}:{secret}".encode("utf-8")).decode("ascii")
            if len(encoded) >= 4:
                secrets_set.add(encoded)
    if not secrets_set:
        return text
    out = text
    for s in sorted(secrets_set, key=len, reverse=True):
        out = out.replace(s, REDACTED_PLACEHOLDER)
    return out


def _collect_credential_secrets(profile_cfg: dict[str, Any] | None) -> list[str]:
    if not isinstance(profile_cfg, dict):
        return []
    creds = profile_cfg.get("credentials") or []
    if not creds:
        return []
    secrets_set: set[str] = set()
    for rule in creds:
        if not isinstance(rule, dict):
            continue
        secret = _resolve_secret(rule)
        if not secret or len(secret) < 4:
            continue
        secrets_set.add(secret)
        raw_scheme = rule.get("scheme")
        scheme = "Bearer" if raw_scheme is None else str(raw_scheme).strip()
        if scheme.lower().startswith("basic:"):
            user = scheme[6:]
            encoded = base64.b64encode(f"{user}:{secret}".encode("utf-8")).decode("ascii")
            if len(encoded) >= 4:
                secrets_set.add(encoded)
    return sorted(secrets_set, key=len, reverse=True)


def _scrub_with_secrets(text: str, secrets: list[str]) -> str:
    out = text
    for s in secrets:
        out = out.replace(s, REDACTED_PLACEHOLDER)
    return out


def _scrub_json_obj(obj: Any, secrets: list[str]) -> tuple[Any, bool]:
    if isinstance(obj, str):
        scrubbed = _scrub_with_secrets(obj, secrets)
        return scrubbed, scrubbed != obj
    if isinstance(obj, list):
        changed = False
        out_list = []
        for item in obj:
            new_item, item_changed = _scrub_json_obj(item, secrets)
            changed = changed or item_changed
            out_list.append(new_item)
        return out_list, changed
    if isinstance(obj, dict):
        changed = False
        out_dict = {}
        for k, v in obj.items():
            new_k = _scrub_with_secrets(k, secrets) if isinstance(k, str) else k
            if new_k != k:
                changed = True
            new_v, v_changed = _scrub_json_obj(v, secrets)
            changed = changed or v_changed
            out_dict[new_k] = new_v
        return out_dict, changed
    return obj, False


def scrub_json_line(line: str, profile_cfg: dict[str, Any] | None) -> str:
    """Scrub secrets from a streaming line that may contain serialized JSON (such as JSON-RPC 2.0 MCP frames).
    Decodes JSON string values before redacting so escaped quotes, backslashes, or \\uXXXX sequences cannot bypass scrubbing."""
    if not line or not isinstance(profile_cfg, dict):
        return line
    secrets = _collect_credential_secrets(profile_cfg)
    if not secrets:
        return line
    stripped = line.lstrip()
    if stripped.startswith("{") or stripped.startswith("["):
        try:
            parsed = json.loads(line)
            scrubbed_obj, changed = _scrub_json_obj(parsed, secrets)
            if changed:
                return json.dumps(scrubbed_obj, ensure_ascii=False)
            return line
        except Exception:
            pass
    return _scrub_with_secrets(line, secrets)


def _derive_signing_key(signing_secret: str) -> bytes:
    return hashlib.sha256(f"aorg-sandbox-proxy-lease-v1:{signing_secret}".encode("utf-8")).digest()


def _b64url_encode(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def _b64url_decode(text: str) -> bytes | None:
    if not text:
        return None
    if any(ch in ("=", "+", "/") or ch.isspace() for ch in text):
        return None
    mod = len(text) % 4
    if mod == 1:
        return None
    padded = text + ("=" * ((4 - mod) % 4))
    try:
        raw = base64.urlsafe_b64decode(padded.encode("ascii"))
    except Exception:
        return None
    if _b64url_encode(raw) != text:
        return None
    return raw


def _create_signed_token(
    agent_name: str,
    thread_key: str,
    profile_cfg: dict[str, Any],
    key: bytes,
    ttl_sec: int,
) -> str:
    creds_payload: list[dict[str, Any]] = []
    for c in profile_cfg.get("credentials") or []:
        if not isinstance(c, dict):
            continue
        entry: dict[str, Any] = {
            "n": str(c.get("name") or ""),
            "h": [str(h) for h in (c.get("hosts") or [])],
            "hd": str(c.get("header") or "Authorization"),
            "s": "Bearer" if c.get("scheme") is None else str(c.get("scheme")),
        }
        if c.get("secret_env"):
            entry["se"] = str(c["secret_env"])
        creds_payload.append(entry)

    payload: dict[str, Any] = {
        "a": agent_name,
        "t": thread_key,
        "p": str(profile_cfg.get("name") or ""),
        "e": str(profile_cfg.get("egress") or "deny_all"),
        "exp": int(time.time()) + ttl_sec,
        "jti": secrets.token_hex(8),
    }
    allowed_hosts = [str(h) for h in (profile_cfg.get("allowed_hosts") or [])]
    if allowed_hosts:
        payload["h"] = allowed_hosts
    if creds_payload:
        payload["c"] = creds_payload

    payload_bytes = json.dumps(payload, separators=(",", ":"), ensure_ascii=True).encode("utf-8")
    signing_input = SIGNED_TOKEN_PREFIX + _b64url_encode(payload_bytes)
    sig = hmac.new(key, signing_input.encode("ascii"), hashlib.sha256).digest()
    return f"{signing_input}.{_b64url_encode(sig)}"


def _try_read_signed_token_expiry(token: str) -> int | None:
    if not token.startswith(SIGNED_TOKEN_PREFIX):
        return None
    rest = token[len(SIGNED_TOKEN_PREFIX) :]
    dot = rest.find(".")
    if dot <= 0:
        return None
    raw = _b64url_decode(rest[:dot])
    if raw is None:
        return None
    try:
        data = json.loads(raw.decode("utf-8"))
        exp = data.get("exp")
        return int(exp) if isinstance(exp, (int, float)) else None
    except Exception:
        return None


class SandboxEgressProxy:
    def __init__(
        self,
        bind_host: str = "127.0.0.1",
        port: int = 0,
        on_audit: Callable[[SandboxAuditEvent], None] | None = None,
        ssl_context: ssl.SSLContext | None = None,
        *,
        proxy_tls: bool = False,
        tls_intercept: str = "off",
        certificate_authority: ProxyCertificateAuthority | None = None,
        proxy_tls_sans: list[str] | None = None,
        signing_secret: str | None = None,
        lease_ttl_sec: int = DEFAULT_LEASE_TTL_SEC,
        resolve_profile: Callable[[str], dict[str, Any] | None] | None = None,
    ) -> None:
        self._bind_host = bind_host
        self._on_audit = on_audit
        self._leases: dict[str, EgressProxyLease] = {}
        self._revoked_tokens: dict[str, int] = {}
        self._lock = threading.Lock()
        cleaned_secret = (signing_secret or "").strip()
        self._signing_key: bytes | None = _derive_signing_key(cleaned_secret) if cleaned_secret else None
        self._lease_ttl_sec = lease_ttl_sec if lease_ttl_sec > 0 else DEFAULT_LEASE_TTL_SEC
        self._resolve_profile = resolve_profile
        self.proxy_tls_enabled = bool(proxy_tls)
        self.tls_intercept_mode = parse_proxy_tls_intercept_mode(tls_intercept)
        self._ca: ProxyCertificateAuthority | None = None
        self._owns_ca = False
        self._proxy_tls_sans: list[str] = []
        self._proxy_ssl_ctx: ssl.SSLContext | None = None
        self._proxy_ssl_ctx_not_after: datetime | None = None

        if self.proxy_tls_enabled or self.tls_intercept_mode != "off":
            if certificate_authority is not None:
                self._ca = certificate_authority
                self._owns_ca = False
            else:
                self._ca = ProxyCertificateAuthority.create_ephemeral()
                self._owns_ca = True
            if self.proxy_tls_enabled:
                effective_bind = "127.0.0.1" if bind_host == "0.0.0.0" else bind_host
                self._proxy_tls_sans = [
                    "127.0.0.1",
                    "::1",
                    "localhost",
                    "host.docker.internal",
                    "host.containers.internal",
                    effective_bind,
                    *(proxy_tls_sans or []),
                ]
                self._proxy_ssl_ctx, self._proxy_ssl_ctx_not_after = self._ca.create_server_ssl_context(
                    "localhost", extra_sans=self._proxy_tls_sans
                )
        self._opener = (
            build_opener(_NoRedirectHandler, HTTPSHandler(context=ssl_context))
            if ssl_context is not None
            else _NO_REDIRECT_OPENER
        )
        parent = self

        class ProxyHandler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, fmt: str, *args: Any) -> None:
                return

            def _auth(self) -> EgressProxyLease | None:
                direct = (self.headers.get("X-Aorg-Proxy-Token") or "").strip()
                if direct:
                    return parent._resolve_lease_token(direct)
                raw = (self.headers.get("Proxy-Authorization") or self.headers.get("Authorization") or "").strip()
                if not raw:
                    return None
                parts = raw.split(" ", 1)
                if len(parts) != 2:
                    return None
                tok = None
                if parts[0].lower() == "basic":
                    try:
                        decoded = base64.b64decode(parts[1]).decode("utf-8")
                        tok = decoded.split(":", 1)[1] if ":" in decoded else decoded
                    except Exception:
                        return None
                elif parts[0].lower() == "bearer":
                    tok = parts[1].strip()
                if not tok:
                    return None
                return parent._resolve_lease_token(tok)

            def _send_text(self, status: int, body: str, extra: dict[str, str] | None = None) -> None:
                self.close_connection = True
                data = body.encode("utf-8")
                self.send_response(status)
                self.send_header("Content-Type", "text/plain; charset=utf-8")
                self.send_header("Content-Length", str(len(data)))
                for k, v in (extra or {}).items():
                    self.send_header(k, v)
                self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(data)

            def _should_intercept_connect(self, profile_cfg: dict[str, Any], host: str, port: int) -> bool:
                if parent._ca is None or parent.tls_intercept_mode == "off":
                    return False
                if parent.tls_intercept_mode == "all":
                    return True
                return find_credential_rule(profile_cfg, host, port) is not None

            def _handle_intercepted_connect(self, lease: EgressProxyLease, host: str, port: int) -> None:
                self.wfile.write(b"HTTP/1.1 200 Connection Established\r\n\r\n")
                self.wfile.flush()

                expected_host = normalize_tls_host(host)
                assert parent._ca is not None
                inner_ctx, _ = parent._ca.create_server_ssl_context(host)
                sni_violation: list[str] = []

                def _check_sni(_ssl_obj: Any, server_name: str | None, _ctx: Any) -> int | None:
                    if server_name:
                        norm_sni = normalize_tls_host(server_name)
                        if norm_sni != expected_host:
                            sni_violation.append(server_name)
                            return ssl.ALERT_DESCRIPTION_UNRECOGNIZED_NAME
                    return None

                inner_ctx.sni_callback = _check_sni
                self.connection.settimeout(30.0)
                bio_stream = _SslBioStream(self.connection, inner_ctx)
                try:
                    bio_stream.do_handshake()
                except Exception:
                    if sni_violation:
                        bad_sni = sni_violation[0]
                        parent._emit(
                            "egress_deny",
                            lease,
                            f"CONNECT TLS SNI mismatch: CONNECT host='{host}', SNI='{bad_sni}'",
                            {"host": host, "sni": bad_sni, "port": str(port), "method": "CONNECT", "tls_intercept": "true"},
                        )
                    return

                try:
                    parsed_req, err_code, err_msg = _read_http_request_from_bio(bio_stream)
                    if err_code is not None:
                        _write_bio_text_response(bio_stream, err_code, err_msg or "Bad Request", err_msg or "Invalid HTTPS request.")
                        return
                    if parsed_req is None:
                        return
                    method, req_target, req_headers, req_body = parsed_req

                    host_hdr = next((v for k, v in req_headers.items() if k.lower() == "host"), "").strip()
                    if host_hdr:
                        parsed_hh = _parse_connect_authority_detail(host_hdr)
                        if parsed_hh is None or normalize_tls_host(parsed_hh[0]) != expected_host or (parsed_hh[2] and parsed_hh[1] != port):
                            parent._emit(
                                "egress_deny",
                                lease,
                                f"CONNECT Host header mismatch: CONNECT='{host}:{port}', Host='{host_hdr}'",
                                {"host": host, "host_header": host_hdr, "port": str(port), "method": method, "tls_intercept": "true"},
                            )
                            _write_bio_text_response(
                                bio_stream,
                                403,
                                "Forbidden",
                                f"Host header '{host_hdr}' does not match CONNECT authority '{host}:{port}'.",
                            )
                            return

                    if req_target.lower().startswith("http://"):
                        parent._emit(
                            "egress_deny",
                            lease,
                            f"CONNECT rejected plaintext http:// target inside HTTPS tunnel for '{host}:{port}'",
                            {"host": host, "port": str(port), "method": method, "tls_intercept": "true"},
                        )
                        _write_bio_text_response(
                            bio_stream,
                            403,
                            "Forbidden",
                            "Plaintext http:// request URI is forbidden inside an intercepted HTTPS CONNECT tunnel.",
                        )
                        return

                    if req_target.lower().startswith("https://"):
                        tp = urlsplit(req_target)
                        try:
                            tp_port = tp.port or 443
                        except ValueError:
                            tp_port = -1
                        if not tp.hostname or normalize_tls_host(tp.hostname) != expected_host or tp_port != port:
                            parent._emit(
                                "egress_deny",
                                lease,
                                f"CONNECT target URI authority mismatch: CONNECT='{host}:{port}', target='{req_target}'",
                                {"host": host, "port": str(port), "method": method, "tls_intercept": "true"},
                            )
                            _write_bio_text_response(
                                bio_stream,
                                403,
                                "Forbidden",
                                f"Request URI authority does not match CONNECT authority '{host}:{port}'.",
                            )
                            return
                        target_url = req_target
                    else:
                        path_part = req_target if req_target.startswith("/") else "/" + req_target
                        port_suffix = "" if port == 443 else f":{port}"
                        target_url = f"https://{_format_url_host(host)}{port_suffix}{path_part}"

                    out_headers: dict[str, str] = {}
                    for k, v in req_headers.items():
                        if k.lower() in (
                            "proxy-authorization", "proxy-connection", "connection", "transfer-encoding", "expect",
                            "x-aorg-proxy-token", "x-aorg-target-host", "x-aorg-target-scheme", "host", "content-length",
                        ):
                            continue
                        out_headers[k] = v

                    rule = find_credential_rule(lease.profile_cfg, host, port)
                    cred_name = ""
                    if rule is not None:
                        secret = _resolve_secret(rule)
                        if secret:
                            header_name = str(rule.get("header") or "Authorization").strip()
                            raw_scheme = rule.get("scheme")
                            scheme = "Bearer" if raw_scheme is None else str(raw_scheme).strip()
                            if scheme.lower().startswith("basic:"):
                                user = scheme[6:]
                                encoded = base64.b64encode(f"{user}:{secret}".encode("utf-8")).decode("ascii")
                                _set_header_case_insensitive(out_headers, header_name, f"Basic {encoded}")
                            else:
                                _set_header_case_insensitive(out_headers, header_name, f"{scheme} {secret}" if scheme else secret)
                            cred_name = str(rule.get("name") or "")

                    parent._emit(
                        "egress_allow",
                        lease,
                        f"{method} {host}:{port}" + (f" (credential={cred_name}, tls_intercept)" if cred_name else " (tls_intercept)"),
                        {"host": host, "port": str(port), "method": method, "credential": cred_name, "tls_intercept": "true"},
                    )

                    req_data: bytes | None = req_body if req_body else (b"" if method.upper() in ("POST", "PUT", "PATCH") else None)
                    req = Request(target_url, data=req_data, headers=out_headers, method=method)
                    try:
                        with parent._opener.open(req, timeout=30) as resp:
                            is_head = method.upper() == "HEAD"
                            is_bodyless = is_head or resp.status in (204, 304) or (100 <= resp.status < 200)
                            rbody = b"" if is_bodyless else _read_bounded_response(resp)
                            if rbody is None:
                                _write_bio_text_response(bio_stream, 502, "Bad Gateway", f"Upstream response exceeded maximum allowed size ({MAX_PROXY_RESPONSE_BYTES} bytes).")
                                return
                            head_lines = [f"HTTP/1.1 {resp.status} {getattr(resp, 'reason', 'OK') or 'OK'}"]
                            head_cl: str | None = None
                            for k, v in resp.headers.items():
                                kl = k.lower()
                                if kl in ("transfer-encoding", "connection"):
                                    continue
                                if kl == "content-length":
                                    if is_head:
                                        head_cl = v
                                    continue
                                head_lines.append(f"{k}: {v}")
                            if is_head:
                                if head_cl is not None:
                                    head_lines.append(f"Content-Length: {head_cl}")
                            elif not is_bodyless:
                                head_lines.append(f"Content-Length: {len(rbody)}")
                            head_lines.append("Connection: close")
                            bio_stream.sendall(("\r\n".join(head_lines) + "\r\n\r\n").encode("latin-1") + rbody)
                    except HTTPError as err:
                        is_head = method.upper() == "HEAD"
                        is_bodyless = is_head or err.code in (204, 304) or (100 <= err.code < 200)
                        rbody = b"" if is_bodyless else _read_bounded_response(err)
                        if rbody is None:
                            _write_bio_text_response(bio_stream, 502, "Bad Gateway", f"Upstream response exceeded maximum allowed size ({MAX_PROXY_RESPONSE_BYTES} bytes).")
                            return
                        head_lines = [f"HTTP/1.1 {err.code} {getattr(err, 'reason', 'Error') or 'Error'}"]
                        head_cl = None
                        for k, v in (err.headers.items() if err.headers else []):
                            kl = k.lower()
                            if kl in ("transfer-encoding", "connection"):
                                continue
                            if kl == "content-length":
                                if is_head:
                                    head_cl = v
                                continue
                            head_lines.append(f"{k}: {v}")
                        if is_head:
                            if head_cl is not None:
                                head_lines.append(f"Content-Length: {head_cl}")
                        elif not is_bodyless:
                            head_lines.append(f"Content-Length: {len(rbody)}")
                        head_lines.append("Connection: close")
                        bio_stream.sendall(("\r\n".join(head_lines) + "\r\n\r\n").encode("latin-1") + rbody)
                    except URLError as err:
                        _write_bio_text_response(bio_stream, 502, "Bad Gateway", f"Upstream error: {err}")
                finally:
                    bio_stream.shutdown()

            def do_CONNECT(self) -> None:  # noqa: N802
                self.close_connection = True
                lease = self._auth()
                if lease is None:
                    self._send_text(407, "Missing or revoked AutoOrg sandbox proxy lease token.", {"Proxy-Authenticate": 'Basic realm="AutoOrgSandbox"'})
                    return
                parsed_auth = parse_connect_authority(self.path)
                if parsed_auth is None:
                    self._send_text(400, f"Malformed CONNECT authority '{self.path}'.")
                    return
                host, port = parsed_auth
                if not is_host_allowed(lease.profile_cfg, host, port):
                    parent._emit("egress_deny", lease, f"CONNECT denied to {host}:{port}", {"host": host, "port": str(port), "method": "CONNECT"})
                    self._send_text(403, f"AutoOrg sandbox egress policy denied host '{host}'.")
                    return
                if self._should_intercept_connect(lease.profile_cfg, host, port):
                    self._handle_intercepted_connect(lease, host, port)
                    return
                parent._emit("egress_allow", lease, f"CONNECT allowed to {host}:{port}", {"host": host, "port": str(port), "method": "CONNECT"})
                try:
                    up = socket.create_connection((host, port), timeout=15)
                except OSError as exc:
                    self._send_text(502, f"Upstream connect failed: {exc}")
                    return
                with up:
                    self.wfile.write(b"HTTP/1.1 200 Connection Established\r\n\r\n")
                    self.wfile.flush()
                    sockets = [self.connection, up]
                    open_readers = set(sockets)
                    while open_readers:
                        ready = [s for s in open_readers if isinstance(s, ssl.SSLSocket) and s.pending() > 0]
                        if not ready:
                            ready, _, _ = select.select(list(open_readers), [], [], 30)
                        if not ready:
                            break
                        for s in ready:
                            try:
                                chunk = s.recv(8192)
                            except OSError:
                                chunk = b""
                            dst = up if s is self.connection else self.connection
                            if not chunk:
                                open_readers.discard(s)
                                if isinstance(dst, ssl.SSLSocket):
                                    try:
                                        dst.unwrap()
                                    except OSError:
                                        pass
                                    open_readers.clear()
                                    break
                                try:
                                    dst.shutdown(socket.SHUT_WR)
                                except OSError:
                                    pass
                                continue
                            try:
                                dst.sendall(chunk)
                            except OSError:
                                open_readers.clear()
                                break

            def _handle_http(self) -> None:
                self.close_connection = True
                lease = self._auth()
                if lease is None:
                    self._send_text(407, "Missing or revoked AutoOrg sandbox proxy lease token.", {"Proxy-Authenticate": 'Basic realm="AutoOrgSandbox"'})
                    return

                target_url = self.path
                if target_url.startswith("/_aorg_gateway/"):
                    rest = target_url[len("/_aorg_gateway/") :]
                    slash = rest.find("/")
                    rule_name = unquote(rest[:slash] if slash >= 0 else rest)
                    upstream_path = rest[slash:] if slash >= 0 else "/"
                    rule = next(
                        (c for c in (lease.profile_cfg.get("credentials") or [])
                         if isinstance(c, dict) and str(c.get("name") or "").lower() == rule_name.lower()),
                        None,
                    )
                    if rule is None:
                        parent._emit("egress_deny", lease, f"Gateway denied unknown credential rule '{rule_name}'", {"rule": rule_name, "method": self.command})
                        self._send_text(403, f"Credential gateway rule '{rule_name}' is not authorized for this sandbox.")
                        return
                    req_host = (self.headers.get("X-Aorg-Target-Host") or "").strip() or str((rule.get("hosts") or [""])[0]).strip()
                    if req_host.startswith("*."):
                        self._send_text(400, "Wildcard credential rule requires an explicit X-Aorg-Target-Host header.")
                        return
                    requested_http = (self.headers.get("X-Aorg-Target-Scheme") or "").strip().lower() == "http"
                    scheme = "http" if requested_http else "https"
                    target_url = f"{scheme}://{req_host}{upstream_path}"
                    gp = urlsplit(target_url)
                    if requested_http and (gp.hostname or "").strip("[]").lower() not in ("127.0.0.1", "localhost", "::1"):
                        parent._emit("egress_deny", lease, f"Gateway denied plaintext HTTP downgrade to non-loopback host '{gp.hostname}' for rule '{rule_name}'", {"host": gp.hostname or "", "rule": rule_name, "method": self.command})
                        self._send_text(400, "X-Aorg-Target-Scheme: http is only permitted for loopback hosts; upstream credentials require HTTPS.")
                        return
                    gport = gp.port or (443 if gp.scheme == "https" else 80)
                    if not gp.hostname or not any(host_matches(str(h), gp.hostname, gport) for h in (rule.get("hosts") or [])):
                        parent._emit("egress_deny", lease, f"Gateway denied host '{gp.hostname}' for rule '{rule_name}'", {"host": gp.hostname or "", "rule": rule_name, "method": self.command})
                        self._send_text(403, f"Host '{gp.hostname}' is not permitted by credential rule '{rule_name}'.")
                        return

                parsed = urlsplit(target_url)
                if parsed.scheme not in ("http", "https") or not parsed.hostname:
                    self._send_text(400, f"Expected absolute HTTP/HTTPS URI (got '{target_url}').")
                    return
                host = parsed.hostname
                port = parsed.port or (443 if parsed.scheme == "https" else 80)
                if not is_host_allowed(lease.profile_cfg, host, port):
                    parent._emit("egress_deny", lease, f"{self.command} denied to {host}:{port}", {"host": host, "port": str(port), "method": self.command})
                    self._send_text(403, f"AutoOrg sandbox egress policy denied host '{host}'.")
                    return

                te = (self.headers.get("Transfer-Encoding") or "").lower()
                if "chunked" in te:
                    self._send_text(411, "Length Required (chunked Transfer-Encoding is not supported; supply Content-Length).")
                    return

                raw_cl = self.headers.get("Content-Length")
                length = 0
                if raw_cl is not None:
                    try:
                        length = int(raw_cl.strip())
                    except ValueError:
                        self._send_text(400, "Invalid Content-Length header.")
                        return
                    if length < 0:
                        self._send_text(400, "Invalid negative Content-Length header.")
                        return
                    if length > MAX_PROXY_BODY_BYTES:
                        self._send_text(413, f"Payload Too Large (max {MAX_PROXY_BODY_BYTES} bytes).")
                        return
                if length > 0:
                    body = self.rfile.read(length)
                    if len(body) < length:
                        self._send_text(400, "Unexpected EOF while reading request body.")
                        return
                else:
                    body = b"" if self.command.upper() in ("POST", "PUT", "PATCH") else None
                out_headers: dict[str, str] = {}
                for k, v in self.headers.items():
                    if k.lower() in (
                        "proxy-authorization", "proxy-connection", "connection", "transfer-encoding", "expect",
                        "x-aorg-proxy-token", "x-aorg-target-host", "x-aorg-target-scheme", "host", "content-length",
                    ):
                        continue
                    out_headers[k] = v

                rule = find_credential_rule(lease.profile_cfg, host, port)
                cred_name = ""
                if rule is not None:
                    secret = _resolve_secret(rule)
                    if secret:
                        header_name = str(rule.get("header") or "Authorization").strip()
                        raw_scheme = rule.get("scheme")
                        scheme = "Bearer" if raw_scheme is None else str(raw_scheme).strip()
                        if scheme.lower().startswith("basic:"):
                            user = scheme[6:]
                            encoded = base64.b64encode(f"{user}:{secret}".encode("utf-8")).decode("ascii")
                            _set_header_case_insensitive(out_headers, header_name, f"Basic {encoded}")
                        else:
                            _set_header_case_insensitive(out_headers, header_name, f"{scheme} {secret}" if scheme else secret)
                        cred_name = str(rule.get("name") or "")

                parent._emit(
                    "egress_allow",
                    lease,
                    f"{self.command} {host}:{port}" + (f" (credential={cred_name})" if cred_name else ""),
                    {"host": host, "port": str(port), "method": self.command, "credential": cred_name},
                )

                req = Request(target_url, data=body, headers=out_headers, method=self.command)
                try:
                    with parent._opener.open(req, timeout=30) as resp:
                        is_head = self.command.upper() == "HEAD"
                        is_bodyless = is_head or resp.status in (204, 304) or (100 <= resp.status < 200)
                        rbody = b"" if is_bodyless else _read_bounded_response(resp)
                        if rbody is None:
                            self._send_text(502, f"Upstream response exceeded maximum allowed size ({MAX_PROXY_RESPONSE_BYTES} bytes).")
                            return
                        self.send_response(resp.status)
                        head_cl: str | None = None
                        for k, v in resp.headers.items():
                            kl = k.lower()
                            if kl in ("transfer-encoding", "connection"):
                                continue
                            if kl == "content-length":
                                if is_head:
                                    head_cl = v
                                continue
                            self.send_header(k, v)
                        if is_head:
                            if head_cl is not None:
                                self.send_header("Content-Length", head_cl)
                        elif not is_bodyless:
                            self.send_header("Content-Length", str(len(rbody)))
                        self.send_header("Connection", "close")
                        self.end_headers()
                        if not is_bodyless and rbody:
                            self.wfile.write(rbody)
                except HTTPError as err:
                    is_head = self.command.upper() == "HEAD"
                    is_bodyless = is_head or err.code in (204, 304) or (100 <= err.code < 200)
                    rbody = b"" if is_bodyless else _read_bounded_response(err)
                    if rbody is None:
                        self._send_text(502, f"Upstream response exceeded maximum allowed size ({MAX_PROXY_RESPONSE_BYTES} bytes).")
                        return
                    self.send_response(err.code)
                    head_cl = None
                    for k, v in (err.headers.items() if err.headers else []):
                        kl = k.lower()
                        if kl in ("transfer-encoding", "connection"):
                            continue
                        if kl == "content-length":
                            if is_head:
                                head_cl = v
                            continue
                        self.send_header(k, v)
                    if is_head:
                        if head_cl is not None:
                            self.send_header("Content-Length", head_cl)
                    elif not is_bodyless:
                        self.send_header("Content-Length", str(len(rbody)))
                    self.send_header("Connection", "close")
                    self.end_headers()
                    if not is_bodyless and rbody:
                        self.wfile.write(rbody)
                except URLError as err:
                    self._send_text(502, f"Upstream error: {err}")

            do_GET = _handle_http
            do_POST = _handle_http
            do_PUT = _handle_http
            do_PATCH = _handle_http
            do_DELETE = _handle_http
            do_HEAD = _handle_http

        class _ProxyServer(ThreadingHTTPServer):
            def process_request_thread(self, request: Any, client_address: Any) -> None:
                try:
                    request.settimeout(30.0)
                except OSError:
                    pass
                if parent.proxy_tls_enabled and parent._ca is not None:
                    try:
                        ssl_ctx = parent._get_proxy_ssl_ctx()
                        request = ssl_ctx.wrap_socket(request, server_side=True)
                    except Exception:
                        try:
                            request.close()
                        except Exception:
                            pass
                        return
                super().process_request_thread(request, client_address)

        self._server = _ProxyServer((bind_host, port), ProxyHandler)
        self._server.daemon_threads = True
        self.port = int(self._server.server_address[1])
        self.bind_host = "127.0.0.1" if bind_host == "0.0.0.0" else bind_host
        self._thread = threading.Thread(target=self._server.serve_forever, daemon=True)
        self._thread.start()

    @property
    def uses_signed_tokens(self) -> bool:
        return self._signing_key is not None

    def _get_proxy_ssl_ctx(self) -> ssl.SSLContext:
        assert self._ca is not None
        now = datetime.now(timezone.utc)
        with self._lock:
            if (
                self._proxy_ssl_ctx is not None
                and self._proxy_ssl_ctx_not_after is not None
                and self._proxy_ssl_ctx_not_after > now + timedelta(minutes=5)
            ):
                return self._proxy_ssl_ctx
            self._proxy_ssl_ctx, self._proxy_ssl_ctx_not_after = self._ca.create_server_ssl_context(
                "localhost", extra_sans=self._proxy_tls_sans
            )
            return self._proxy_ssl_ctx

    @property
    def ca_cert_pem(self) -> str | None:
        return self._ca.ca_cert_pem if self._ca is not None else None

    def _emit(self, kind: str, lease: EgressProxyLease, summary: str, attrs: dict[str, str]) -> None:
        if self._on_audit is not None:
            self._on_audit(SandboxAuditEvent(utc_now_iso(), kind, lease.agent_name, lease.thread_key, summary, attrs))

    def _resolve_lease_token(self, token: str) -> EgressProxyLease | None:
        if not token:
            return None
        with self._lock:
            if token in self._revoked_tokens:
                return None
            local = self._leases.get(token)
            if local is not None:
                if token.startswith(SIGNED_TOKEN_PREFIX):
                    exp = _try_read_signed_token_expiry(token)
                    if exp is None or exp <= int(time.time()):
                        self._leases.pop(token, None)
                        return None
                return local
        return self._try_validate_signed_token(token)

    def _try_validate_signed_token(self, token: str) -> EgressProxyLease | None:
        if self._signing_key is None or not token.startswith(SIGNED_TOKEN_PREFIX):
            return None
        rest = token[len(SIGNED_TOKEN_PREFIX) :]
        dot = rest.find(".")
        if dot <= 0 or dot == len(rest) - 1 or "." in rest[dot + 1 :]:
            return None
        payload_b64 = rest[:dot]
        sig_b64 = rest[dot + 1 :]
        provided_sig = _b64url_decode(sig_b64)
        if provided_sig is None:
            return None
        signing_input = SIGNED_TOKEN_PREFIX + payload_b64
        expected_sig = hmac.new(self._signing_key, signing_input.encode("ascii"), hashlib.sha256).digest()
        if not hmac.compare_digest(provided_sig, expected_sig):
            return None
        payload_bytes = _b64url_decode(payload_b64)
        if payload_bytes is None:
            return None
        try:
            payload = json.loads(payload_bytes.decode("utf-8"))
        except Exception:
            return None
        if not isinstance(payload, dict):
            return None
        exp = payload.get("exp")
        if not isinstance(exp, (int, float)) or int(exp) <= int(time.time()):
            return None

        profile_name = str(payload.get("p") or "")
        local_profile = self._resolve_profile(profile_name) if (profile_name and self._resolve_profile) else None
        local_creds = (local_profile.get("credentials") or []) if isinstance(local_profile, dict) else []

        creds: list[dict[str, Any]] = []
        for c in payload.get("c") or []:
            if not isinstance(c, dict):
                continue
            cname = str(c.get("n") or "")
            local_rule = next(
                (r for r in local_creds if isinstance(r, dict) and str(r.get("name") or "").lower() == cname.lower()),
                None,
            )
            rule: dict[str, Any] = {
                "name": cname,
                "hosts": list(c.get("h") or []),
                "header": str(c.get("hd") or "Authorization"),
                "scheme": "" if c.get("s") is None else str(c.get("s")),
            }
            if c.get("se"):
                rule["secret_env"] = str(c["se"])
            if local_rule and local_rule.get("secret_value"):
                rule["secret_value"] = local_rule["secret_value"]
            creds.append(rule)

        profile_cfg: dict[str, Any] = {
            "name": profile_name,
            "egress": str(payload.get("e") or "deny_all"),
            "allowed_hosts": list(payload.get("h") or []),
            "credentials": creds,
        }
        return EgressProxyLease(token, str(payload.get("a") or ""), str(payload.get("t") or ""), profile_cfg)

    def register_lease(self, agent_name: str, thread_key: str, profile_cfg: dict[str, Any]) -> str:
        if self._signing_key is not None:
            tok = _create_signed_token(agent_name, thread_key, profile_cfg, self._signing_key, self._lease_ttl_sec)
        else:
            tok = "aorg_px_" + secrets.token_hex(20)
        with self._lock:
            self._leases[tok] = EgressProxyLease(tok, agent_name, thread_key, profile_cfg)
        return tok

    def revoke_lease(self, token: str) -> bool:
        with self._lock:
            removed = self._leases.pop(token, None) is not None
            if token.startswith(SIGNED_TOKEN_PREFIX):
                now = int(time.time())
                expired = [k for k, v in self._revoked_tokens.items() if v <= now]
                for k in expired:
                    self._revoked_tokens.pop(k, None)
                if token not in self._revoked_tokens:
                    exp = _try_read_signed_token_expiry(token) or (now + self._lease_ttl_sec)
                    self._revoked_tokens[token] = exp
                    return True
            return removed

    def build_proxy_url(self, token: str, host_override: str | None = None) -> str:
        scheme = "https" if self.proxy_tls_enabled else "http"
        return f"{scheme}://aorg:{token}@{_format_url_host(host_override or self.bind_host)}:{self.port}"

    def build_gateway_url(self, rule_name: str, host_override: str | None = None) -> str:
        scheme = "https" if self.proxy_tls_enabled else "http"
        return f"{scheme}://{_format_url_host(host_override or self.bind_host)}:{self.port}/_aorg_gateway/{quote(rule_name, safe='')}"

    def close(self) -> None:
        try:
            self._server.shutdown()
            self._server.server_close()
        except Exception:
            pass
        if self._owns_ca and self._ca is not None:
            try:
                self._ca.close()
            except Exception:
                pass
