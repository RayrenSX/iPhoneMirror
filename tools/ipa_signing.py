"""Local IPA signing worker. Credentials travel only through JSON on stdin.

Signing/provisioning uses the MIT iPASide engine at the revision in
ipaside_engine/UPSTREAM.json. Installation stays on the host's existing bridge.
"""
from __future__ import annotations

from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import stat
import sys
from tempfile import TemporaryDirectory
import uuid
import zipfile

MAX_IPA = 512 * 1024 * 1024
MAX_EXPANDED = 4 * 1024 * 1024 * 1024
MAX_ENTRY = 512 * 1024 * 1024
MAX_REQUEST = 256 * 1024


class SigningFailure(Exception):
    def __init__(self, code, detail=""):
        self.code = code
        super().__init__(detail or code)


def _path(value, suffixes=None, maximum=MAX_IPA):
    if not isinstance(value, str) or not value or len(value) > 32768:
        raise SigningFailure("IPA_INVALID_FILE")
    path = Path(value)
    if not path.is_absolute() or not path.is_file() or not 0 < path.stat().st_size <= maximum:
        raise SigningFailure("IPA_INVALID_FILE")
    if suffixes and path.suffix.lower() not in suffixes:
        raise SigningFailure("IPA_INVALID_FILE")
    return path


def inspect_package(value):
    path = _path(value, {".ipa"})
    with zipfile.ZipFile(path) as archive:
        entries = archive.infolist()
        if len(entries) > 100000 or sum(entry.file_size for entry in entries) > MAX_EXPANDED:
            raise SigningFailure("IPA_INVALID_FILE")
        names = set()
        for entry in entries:
            name = entry.filename.replace("\\", "/")
            parts = name.rstrip("/").split("/")
            if (not parts or name.startswith("/") or any(p in ("", "..", ".") or ":" in p or "\0" in p for p in parts)
                    or name.casefold() in names or entry.flag_bits & 1 or entry.file_size > MAX_ENTRY
                    or stat.S_ISLNK(entry.external_attr >> 16)):
                raise SigningFailure("IPA_INVALID_FILE")
            names.add(name.casefold())
        roots = [entry.filename for entry in entries if re.fullmatch(r"Payload/[^/]+\.app/Info\.plist", entry.filename)]
        if len(roots) != 1:
            raise SigningFailure("IPA_INVALID_FILE")
    from ipaside_engine import ipa
    metadata = ipa.inspect(str(path))
    # Icons can be very large and are unnecessary for this installation flow.
    metadata.pop("icon", None)
    if not metadata.get("bundle_id"):
        raise SigningFailure("IPA_INVALID_FILE")
    return metadata


def _read_signing_file(path, request):
    data = path.read_bytes()
    if request.get("protectedFiles") is True:
        from ipaside_engine.protected_state import _crypt
        return _crypt(data, False)
    return data


def _signing_path(path, request, suffixes=None):
    overhead = 4096 if request.get("protectedFiles") is True else 0
    return _path(path, suffixes, 8 * 1024 * 1024 + overhead)


def _load_identity(request):
    from cryptography import x509
    from cryptography.hazmat.primitives import serialization
    from cryptography.hazmat.primitives.serialization import pkcs12
    password = request.get("certificatePassword", "")
    if not isinstance(password, str):
        raise SigningFailure("IPA_BAD_CERTIFICATE")
    try:
        certificate = _read_signing_file(_signing_path(request.get("certificate"), request), request)
        if request["mode"] == "p12":
            key, cert, chain = pkcs12.load_key_and_certificates(certificate, password.encode() if password else None)
        else:
            cert = (x509.load_pem_x509_certificate(certificate) if b"-----BEGIN" in certificate
                    else x509.load_der_x509_certificate(certificate))
            raw = _read_signing_file(_signing_path(request.get("privateKey"), request), request)
            loader = serialization.load_pem_private_key if b"-----BEGIN" in raw else serialization.load_der_private_key
            key = loader(raw, password.encode() if password else None)
            chain = []
        if key is None or cert is None:
            raise ValueError("Missing key or certificate")
        if key.public_key().public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo) != \
                cert.public_key().public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo):
            raise ValueError("Certificate and key do not match")
        if not cert.not_valid_before_utc <= datetime.now(timezone.utc) < cert.not_valid_after_utc:
            raise SigningFailure("IPA_CERTIFICATE_EXPIRED")
        return key, cert, chain
    except SigningFailure:
        raise
    except (ValueError, TypeError, OSError) as error:
        raise SigningFailure("IPA_BAD_CERTIFICATE") from error


def _bundle_pattern(profile):
    return profile.get("Entitlements", {}).get("application-identifier", "").partition(".")[2]


def _matches_bundle(pattern, bundle_id):
    return pattern == bundle_id or pattern.endswith("*") and bundle_id.startswith(pattern[:-1])


def _check_profile(profile, certificate_der, udid):
    expiration = profile.get("ExpirationDate")
    if not isinstance(expiration, datetime) or expiration.replace(tzinfo=timezone.utc) <= datetime.now(timezone.utc):
        raise SigningFailure("IPA_PROFILE_EXPIRED")
    if certificate_der not in profile.get("DeveloperCertificates", []):
        raise SigningFailure("IPA_PROFILE_CERTIFICATE_MISMATCH")
    devices = profile.get("ProvisionedDevices", [])
    if not profile.get("ProvisionsAllDevices") and not any(
            str(item).replace("-", "").lower() == udid.replace("-", "").lower() for item in devices):
        raise SigningFailure("IPA_PROFILE_DEVICE_MISMATCH")
    if not _bundle_pattern(profile):
        raise SigningFailure("IPA_PROFILE_INVALID")


def _device(request):
    udid = request.get("udid")
    if not isinstance(udid, str) or not udid.strip():
        raise SigningFailure("IPA_DEVICE_REQUIRED")
    return udid


def _bundle_id(value):
    if not isinstance(value, str) or not re.fullmatch(r"[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+", value):
        raise SigningFailure("IPA_INVALID_BUNDLE_ID")
    return value


def _load_certificate_profiles(request):
    from cryptography.hazmat.primitives import serialization
    from ipaside_engine.signer.profile import read_plist
    udid = _device(request)
    if request.get("mode") not in ("p12", "pem"):
        raise SigningFailure("IPA_INVALID_MODE")
    key, certificate, chain = _load_identity(request)
    certificate_der = certificate.public_bytes(serialization.Encoding.DER)
    profiles = request.get("profiles")
    if not isinstance(profiles, list) or not 1 <= len(profiles) <= 64:
        raise SigningFailure("IPA_PROFILE_REQUIRED")
    entries = []
    for value in profiles:
        try:
            path = _signing_path(value, request, {".mobileprovision", ".provisionprofile"})
            contents = _read_signing_file(path, request)
            profile = read_plist(contents)
            pattern = _bundle_pattern(profile)
        except Exception as error:
            raise SigningFailure("IPA_PROFILE_INVALID") from error
        try:
            _check_profile(profile, certificate_der, udid)
            issue = None
        except SigningFailure as error:
            issue = error
        entries.append((contents, pattern, issue))
    return key, certificate, chain, entries


def _select_profile(entries, bundle_id):
    matches = sorted((entry for entry in entries if _matches_bundle(entry[1], bundle_id)),
                     key=lambda entry: (entry[1].endswith("*"), -len(entry[1])))
    for path, _, issue in matches:
        if issue is None:
            return path
    if matches:
        raise matches[0][2]
    raise SigningFailure("IPA_PROFILE_BUNDLE_MISMATCH")


def _set_anisette_server(request):
    server = request.get("anisetteServer", "").strip()
    if server:
        from urllib.parse import urlparse
        parsed = urlparse(server)
        if parsed.scheme != "https" or not parsed.hostname or parsed.username or parsed.password:
            raise SigningFailure("IPA_INVALID_ANISETTE_SERVER")
        os.environ["IPASIDE_ANISETTE_SERVER"] = server
    else:
        os.environ.pop("IPASIDE_ANISETTE_SERVER", None)
    os.environ.pop("IPASIDE_ANISETTE", None)


def _account(request):
    email = request.get("email")
    if not isinstance(email, str) or "@" not in email:
        raise SigningFailure("IPA_ACCOUNT_REQUIRED")
    return email


def _require_cached_account(gsa, email):
    try:
        gsa.load_session(email)
    except (gsa.GsaError, OSError, ValueError, KeyError) as error:
        raise SigningFailure("IPA_ACCOUNT_REQUIRED") from error


def sign_package(request, workspace):
    from ipaside_engine import signing, ipa
    metadata = inspect_package(request.get("path"))
    mode = request.get("mode")
    if mode not in ("apple_id", "p12", "pem"):
        raise SigningFailure("IPA_INVALID_MODE")
    udid = _device(request)
    bundle_id = _bundle_id(request.get("bundleId") or metadata["bundle_id"])
    remove_extensions = request.get("removeExtensions", False)
    if type(remove_extensions) is not bool:
        raise SigningFailure("IPA_INVALID_REQUEST")
    extension_profiles = {}
    with TemporaryDirectory(dir=workspace) as directory:
        signing_directory = Path(directory)
        if mode == "apple_id":
            from ipaside_engine import gsa, provision
            from requests import HTTPError
            email = _account(request)
            _require_cached_account(gsa, email)
            _set_anisette_server(request)
            gsa._trace = lambda *_args, **_kwargs: None
            try:
                with gsa.acting_as(email):
                    bundle_id = provision.team_scoped_bundle_id(bundle_id)
                    extensions = ipa.extension_identities(request["path"]) if not remove_extensions else []
                    assets = provision.ensure_signing_assets(bundle_id, udid,
                        app_name=metadata.get("display_name") or "iPhoneMirror App",
                        device_name=request.get("deviceName") or "Mirract device",
                        app_groups=ipa.app_group_identifiers(request["path"]),
                        extension_bundle_ids=[identity for _, identity in extensions],
                        original_bundle_id=metadata["bundle_id"], output_directory=signing_directory)
            except HTTPError as error:
                if error.response is not None and error.response.status_code == 401:
                    raise SigningFailure("IPA_ACCOUNT_REQUIRED") from error
                raise
            p12_path, profile_path = Path(assets["p12_path"]), Path(assets["profile_path"])
            password = assets["p12_password"]
            extension_profiles = assets.get("extension_profiles", {})
        else:
            from cryptography.hazmat.primitives import serialization
            from cryptography.hazmat.primitives.serialization import pkcs12
            key, certificate, chain, entries = _load_certificate_profiles(request)
            def materialize(identifier, name):
                path = signing_directory / (name + ".mobileprovision")
                path.write_bytes(_select_profile(entries, identifier))
                return path

            profile_path = materialize(bundle_id, "main")
            if not remove_extensions:
                for index, (_, identifier) in enumerate(ipa.extension_identities(request["path"])):
                    mapped = bundle_id + identifier[len(metadata["bundle_id"]):] if identifier.startswith(metadata["bundle_id"] + ".") else identifier
                    extension_profiles[identifier] = str(materialize(mapped, f"extension-{index}"))
            password = uuid.uuid4().hex
            p12_path = signing_directory / "identity.p12"
            p12_path.write_bytes(pkcs12.serialize_key_and_certificates(b"iPhoneMirror", key, certificate, chain,
                                  serialization.BestAvailableEncryption(password.encode())))
        output = workspace / (uuid.uuid4().hex + ".ipa")
        signing.sign_ipa(request["path"], str(output), p12_path=str(p12_path), p12_password=password,
                         profile_path=str(profile_path), bundle_id=bundle_id, remove_extensions=remove_extensions,
                         remove_watch=remove_extensions, remove_uisd=False, extension_profiles=extension_profiles,
                         temp_folder=str(workspace))
        inspect_package(str(output))
        return {"path": str(output), "bundleId": bundle_id, "status": "signed"}


def execute(request, workspace):
    action = request.get("action")
    if action == "inspect":
        return inspect_package(request.get("path"))
    if action == "sign":
        return sign_package(request, workspace)
    if action == "validate_identity":
        _, _, _, entries = _load_certificate_profiles(request)
        for _, _, issue in entries:
            if issue is not None:
                raise issue
        if request.get("bundleId"):
            _select_profile(entries, _bundle_id(request["bundleId"]))
        return {"status": "valid"}
    if action == "account_status":
        from ipaside_engine import gsa
        _set_anisette_server(request)
        _require_cached_account(gsa, _account(request))
        if request.get("bundleId"):
            _bundle_id(request["bundleId"])
        return {"status": "authenticated"}
    if action in ("login", "verify"):
        from ipaside_engine import gsa
        email, password = _account(request), request.get("password")
        if not isinstance(password, str) or not password:
            raise SigningFailure("IPA_ACCOUNT_REQUIRED")
        # Never allow request bodies or account tokens into diagnostic files.
        gsa._trace = lambda *_args, **_kwargs: None
        _set_anisette_server(request)
        if action == "login":
            return gsa.begin_login(email, password)
        code = request.get("code", "").strip()
        if not re.fullmatch(r"\d{6}", code):
            raise SigningFailure("IPA_CODE_REQUIRED")
        return gsa.complete_2fa(email, password, code)
    raise SigningFailure("IPA_INVALID_REQUEST")


def run_worker(workspace):
    workspace = Path(workspace).resolve()
    if not workspace.is_dir():
        return 2
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8")
    while True:
        line = sys.stdin.buffer.readline(MAX_REQUEST + 1)
        if not line:
            return 0
        request = None
        try:
            if len(line) > MAX_REQUEST:
                return 2
            request = json.loads(line)
            if not isinstance(request, dict):
                raise SigningFailure("IPA_INVALID_REQUEST")
            result = execute(request, workspace)
            response = {"success": True, "result": result}
        except Exception as error:
            # No repr(request), traceback, password, certificate key or tokens.
            code = error.code if isinstance(error, SigningFailure) else "IPA_SIGNING_FAILED"
            from ipaside_engine.errors import EngineError
            from ipaside_engine.signer.binary import SignError
            detail = str(error)[:1200] if isinstance(error, (EngineError, SignError)) else ""
            if isinstance(request, dict):
                for field in ("password", "certificatePassword", "code"):
                    secret = request.get(field)
                    if isinstance(secret, str) and secret:
                        detail = detail.replace(secret, "[redacted]")
            response = {"success": False, "code": code, "message": detail}
        print(json.dumps(response, ensure_ascii=True), flush=True)


if __name__ == "__main__":
    raise SystemExit(run_worker(sys.argv[1]))
