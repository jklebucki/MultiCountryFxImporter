#!/usr/bin/env python3
"""Check or reset the password of a user in auth.db (ASP.NET Core Identity, SQLite) from the server shell.

The password is typed at a hidden prompt; it is never passed on the command line or printed.

Usage (run as the service account so new SQLite files keep the right owner):
  sudo -u www-data python3 scripts/auth-password.py check admin
  sudo -u www-data python3 scripts/auth-password.py reset admin
  ... [--db /var/www/dotnetapps/MultiCountryFxImporter/publish/auth.db]

check  - says whether the typed password matches the stored hash (read-only).
reset  - sets a new password (Identity v3 hash: PBKDF2-HMAC-SHA512, 100 000 iterations), rotates the
         security stamp (signs the user out everywhere), clears lockout and removes the forced-reset claim.
         A copy of auth.db is written next to it first.
"""
import argparse
import base64
import getpass
import hashlib
import hmac
import os
import secrets
import sqlite3
import struct
import sys
import uuid
from datetime import datetime

DEFAULT_DB = "/var/www/dotnetapps/MultiCountryFxImporter/publish/auth.db"
PRF_NAMES = {0: "sha1", 1: "sha256", 2: "sha512"}


def verify_v3(stored: str, password: str) -> bool:
    data = base64.b64decode(stored)
    if not data or data[0] != 0x01:
        raise ValueError("Unsupported password hash format (expected Identity v3).")
    prf, iterations, salt_length = struct.unpack(">III", data[1:13])
    salt = data[13:13 + salt_length]
    expected = data[13 + salt_length:]
    actual = hashlib.pbkdf2_hmac(PRF_NAMES[prf], password.encode("utf-8"), salt, iterations, len(expected))
    return hmac.compare_digest(actual, expected)


def hash_v3(password: str) -> str:
    salt = secrets.token_bytes(16)
    iterations = 100_000
    subkey = hashlib.pbkdf2_hmac("sha512", password.encode("utf-8"), salt, iterations, 32)
    return base64.b64encode(b"\x01" + struct.pack(">III", 2, iterations, len(salt)) + salt + subkey).decode("ascii")


def policy_errors(password: str) -> list:
    """Default ASP.NET Core Identity password rules (the API does not change them)."""
    errors = []
    if len(password) < 6:
        errors.append("at least 6 characters")
    if not any(ch.isdigit() for ch in password):
        errors.append("a digit")
    if not any(ch.islower() for ch in password):
        errors.append("a lowercase letter")
    if not any(ch.isupper() for ch in password):
        errors.append("an uppercase letter")
    if all(ch.isalnum() for ch in password):
        errors.append("a non-alphanumeric character")
    return errors


def find_user(connection, login: str):
    row = connection.execute(
        "SELECT Id, UserName, PasswordHash FROM AspNetUsers WHERE NormalizedUserName = ? OR NormalizedEmail = ?",
        (login.upper(), login.upper())).fetchone()
    if row is None:
        sys.exit(f"User '{login}' not found (looked up by user name and e-mail).")
    return row


def check(db: str, login: str) -> None:
    connection = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    _, user_name, stored = find_user(connection, login)
    if not stored:
        sys.exit(f"User '{user_name}' has no password set.")
    password = getpass.getpass(f"Password for {user_name}: ")
    if verify_v3(stored, password):
        print("MATCH: this is the stored password. If the login page still rejects it, the problem is elsewhere.")
    else:
        print("NO MATCH: the stored password is different.")
        sys.exit(1)


def reset(db: str, login: str) -> None:
    connection = sqlite3.connect(db)
    user_id, user_name, _ = find_user(connection, login)
    password = getpass.getpass(f"New password for {user_name}: ")
    errors = policy_errors(password)
    if errors:
        sys.exit("The password needs " + ", ".join(errors) + ".")
    if getpass.getpass("Repeat the new password: ") != password:
        sys.exit("The passwords do not match; nothing changed.")

    backup = f"{db}.before-password-reset-{datetime.now():%Y%m%d%H%M%S}"
    source = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    target = sqlite3.connect(backup)
    source.backup(target)
    target.close()
    source.close()
    os.chmod(backup, 0o600)

    with connection:
        connection.execute(
            "UPDATE AspNetUsers SET PasswordHash = ?, SecurityStamp = ?, ConcurrencyStamp = ?, "
            "AccessFailedCount = 0, LockoutEnd = NULL WHERE Id = ?",
            (hash_v3(password), uuid.uuid4().hex.upper(), str(uuid.uuid4()), user_id))
        connection.execute(
            "DELETE FROM AspNetUserClaims WHERE UserId = ? AND ClaimType = 'pwd_reset_required'", (user_id,))
    connection.close()
    print(f"Password for {user_name} changed. Backup of the previous database: {backup}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("action", choices=["check", "reset"])
    parser.add_argument("login", help="user name or e-mail")
    parser.add_argument("--db", default=DEFAULT_DB)
    args = parser.parse_args()
    if not os.path.isfile(args.db):
        sys.exit(f"Database not found: {args.db}")
    (check if args.action == "check" else reset)(args.db, args.login)


if __name__ == "__main__":
    main()
