"""Tests for the Plaud Note client and the ``transcribe plaud`` flow.

All plaude invocations go through an injected fake runner, so the suite is
fully offline; the JSON payloads mirror what ``plaude files list --output
json`` actually prints (see the plaude-cli user guide).
"""

from __future__ import annotations

import json
import sys

import pytest

from transcribe.plaud import client as plaud_client
from transcribe.plaud.client import (
    PlaudClient,
    PlaudError,
    Recording,
    describe_failure,
    find_plaud,
    format_bytes,
    format_duration,
    parse_recordings,
)
from transcribe.plaud.plaud import PlaudListArgs, format_recording, run_plaud_list

# -- fixtures -----------------------------------------------------------------

ASR_6S = 27033  # 80-byte Opus frames, 20 ms each -> 6.75 s
ASR_64S = 257121  # -> 64.28 s

SAMPLE_JSON = json.dumps(
    [
        {
            "id": "1775583902",
            "kind": "note",
            "started_at_unix_seconds": 1775583902,
            "wav_size": 0,
            "asr_size": ASR_6S,
        },
        {
            "id": "1775589180",
            "kind": "note",
            "started_at_unix_seconds": 1775589180,
            "wav_size": 0,
            "asr_size": ASR_64S,
        },
    ]
)


def recording(
    id: str = "1775583902",
    kind: str = "note",
    t: int = 1775583902,
    wav: int = 0,
    asr: int = ASR_6S,
) -> Recording:
    return Recording(id=id, kind=kind, started_at_unix_seconds=t, wav_size=wav, asr_size=asr)


def make_client(payload: str = SAMPLE_JSON, rc: int = 0, stderr: str = "") -> PlaudClient:
    def runner(cmd):
        return rc, payload, stderr

    return PlaudClient(plaude="plaude", runner=runner)


class FakeClient:
    def __init__(self, recordings: list[Recording] | None = None, error: Exception | None = None):
        self.calls: list[tuple[str, str | None]] = []
        self.recordings = recordings or []
        self.error = error

    def list_recordings(self, backend: str = "ble", mount: str | None = None):
        self.calls.append((backend, mount))
        if self.error:
            raise self.error
        return self.recordings


# -- find / default runner ------------------------------------------------------


def test_find_plaud(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(plaud_client.shutil, "which", lambda name: "/usr/bin/plaude")
    assert find_plaud() == "/usr/bin/plaude"
    monkeypatch.setattr(plaud_client.shutil, "which", lambda name: None)
    assert find_plaud() is None


def test_default_runner_success() -> None:
    rc, out, err = plaud_client.default_runner(
        [sys.executable, "-c", "import sys; print('hi'); print('oops', file=sys.stderr)"]
    )
    assert rc == 0
    assert "hi" in out
    assert "oops" in err


def test_default_runner_unstartable() -> None:
    rc, out, err = plaud_client.default_runner(["transcribe-definitely-not-a-real-binary"])
    assert rc == 1
    assert out == ""
    assert "could not be started" in err


def test_default_runner_timeout() -> None:
    rc, out, err = plaud_client.default_runner(
        [sys.executable, "-c", "import time; time.sleep(5)"], timeout=0.2
    )
    assert rc == 1
    assert "could not be started" in err


# -- Recording / formatting -------------------------------------------------------


def test_recording_started_at() -> None:
    assert recording(t=0).started_at.year == 1970


def test_recording_duration() -> None:
    # BLE: Opus ASR, 80 bytes per 20 ms frame
    assert recording(wav=0, asr=ASR_6S).duration_seconds == pytest.approx(6.75825)
    # USB: 16-bit mono 16 kHz PCM, minus ~512-byte header
    assert recording(wav=32512, asr=0).duration_seconds == pytest.approx(1.0)
    # WAV smaller than the header estimate -> 0, not negative
    assert recording(wav=200, asr=0).duration_seconds == 0.0
    assert recording(wav=0, asr=0).duration_seconds == 0.0


def test_format_bytes() -> None:
    assert format_bytes(5) == "5 B"
    assert format_bytes(2048) == "2.0 KB"
    assert format_bytes(3 * 1024**2) == "3.0 MB"


def test_format_duration() -> None:
    assert format_duration(0) == "—"
    assert format_duration(5.9) == "5s"
    assert format_duration(64.2) == "1m 04s"


def test_size_label() -> None:
    assert recording(wav=0, asr=ASR_6S).size_label() == "26.4 KB asr"
    assert recording(wav=32512, asr=0).size_label() == "31.8 KB wav"
    assert recording(wav=32512, asr=ASR_6S).size_label() == "31.8 KB wav, 26.4 KB asr"
    assert recording(wav=0, asr=0).size_label() == "—"


def test_format_recording() -> None:
    line = format_recording(recording())
    assert line.startswith("1775583902")
    assert "note" in line
    assert "6s" in line
    assert "26.4 KB asr" in line


# -- parse_recordings ---------------------------------------------------------------


def test_parse_recordings_valid() -> None:
    recordings = parse_recordings(SAMPLE_JSON)
    assert [r.id for r in recordings] == ["1775583902", "1775589180"]
    assert recordings[0].kind == "note"
    assert recordings[1].asr_size == ASR_64S


def test_parse_recordings_empty_list() -> None:
    assert parse_recordings("[]") == []


@pytest.mark.parametrize(
    "payload",
    [
        "not json at all",
        '{"id": "1"}',  # object, not array
        "null",
    ],
)
def test_parse_recordings_bad_payload(payload: str) -> None:
    with pytest.raises(PlaudError):
        parse_recordings(payload)


def test_parse_recordings_entry_not_dict() -> None:
    with pytest.raises(PlaudError, match="not a JSON object"):
        parse_recordings("[1, 2]")


def test_parse_recordings_missing_keys() -> None:
    with pytest.raises(PlaudError, match="missing keys: wav_size, asr_size"):
        parse_recordings('[{"id": "1", "kind": "note", "started_at_unix_seconds": 0}]')


def test_parse_recordings_invalid_value() -> None:
    entry = {
        "id": "1",
        "kind": "note",
        "started_at_unix_seconds": 0,
        "wav_size": "huge",
        "asr_size": 0,
    }
    with pytest.raises(PlaudError, match="invalid value"):
        parse_recordings(json.dumps([entry]))


# -- describe_failure ----------------------------------------------------------------


def test_describe_failure_device_unreachable() -> None:
    exc = describe_failure(69, "error: no Plaud Note in range\n")
    assert exc.args[0] == "the Plaud Note is unreachable (error: no Plaud Note in range)"
    assert "switched on" in exc.hint


def test_describe_failure_device_unreachable_no_detail() -> None:
    exc = describe_failure(69, "")
    assert exc.args[0] == "the Plaud Note is unreachable"


def test_describe_failure_auth_required() -> None:
    exc = describe_failure(77, "")
    assert "auth token" in exc.args[0]
    assert "plaude auth bootstrap" in exc.hint


def test_describe_failure_token_rejected() -> None:
    exc = describe_failure(78, "")
    assert "rejected" in exc.args[0]
    assert exc.hint


def test_describe_failure_generic() -> None:
    exc = describe_failure(3, "line one\nboom\n")
    assert exc.args[0] == "plaude failed with exit code 3: boom"
    assert exc.hint == ""
    assert describe_failure(3, "").args[0] == "plaude failed with exit code 3"


# -- PlaudClient ---------------------------------------------------------------------


def test_client_not_installed(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(plaud_client, "find_plaud", lambda: None)
    with pytest.raises(PlaudError, match="not installed") as excinfo:
        PlaudClient()
    assert "plaude" in excinfo.value.hint


def test_client_unknown_backend() -> None:
    with pytest.raises(PlaudError, match="unknown plaude backend"):
        make_client().list_recordings("modem")


def test_client_builds_command(monkeypatch: pytest.MonkeyPatch) -> None:
    seen: list[list[str]] = []

    def runner(cmd):
        seen.append(list(cmd))
        return 0, "[]", ""

    client = PlaudClient(plaude="/opt/plaude", runner=runner)
    client.list_recordings("ble")
    assert seen[0] == ["/opt/plaude", "--backend", "ble", "files", "list", "--output", "json"]
    client.list_recordings("usb", mount="/run/media/x/PLAUD")
    assert seen[1] == [
        "/opt/plaude",
        "--backend",
        "usb",
        "--mount",
        "/run/media/x/PLAUD",
        "files",
        "list",
        "--output",
        "json",
    ]


def test_client_returns_recordings() -> None:
    assert [r.id for r in make_client().list_recordings()] == ["1775583902", "1775589180"]


def test_client_maps_error_codes() -> None:
    with pytest.raises(PlaudError, match="unreachable"):
        make_client(rc=69, stderr="gone").list_recordings()
    with pytest.raises(PlaudError, match="auth token"):
        make_client(rc=77).list_recordings()
    with pytest.raises(PlaudError, match="rejected"):
        make_client(rc=78).list_recordings()


def test_client_bad_json() -> None:
    with pytest.raises(PlaudError, match="did not print JSON"):
        make_client(payload="table, not json").list_recordings()


# -- run_plaud_list --------------------------------------------------------------------


def test_run_plaud_list_table() -> None:
    fake = FakeClient(
        recordings=[recording(), recording(id="1775589180", t=1775589180, asr=ASR_64S)]
    )
    lines: list[str] = []
    rc = run_plaud_list(PlaudListArgs(), print_fn=lines.append, client=fake)
    text = "\n".join(lines)
    assert rc == 0
    assert fake.calls == [("ble", None)]
    assert "Connecting to the Plaud Note (ble) ..." in text
    assert "1775583902" in text and "1775589180" in text
    assert "1m 04s" in text
    assert "2 recording(s) on the device." in text
    assert "only unsynced recordings" in text  # BLE note


def test_run_plaud_list_empty_ble_and_usb() -> None:
    fake = FakeClient()
    lines: list[str] = []
    assert run_plaud_list(PlaudListArgs(), print_fn=lines.append, client=fake) == 0
    assert "No recordings on the device." in "\n".join(lines)
    assert "only unsynced recordings" in "\n".join(lines)

    lines.clear()
    assert (
        run_plaud_list(
            PlaudListArgs(backend="usb", mount="/mnt/p"), print_fn=lines.append, client=fake
        )
        == 0
    )
    assert fake.calls[-1] == ("usb", "/mnt/p")
    assert "No recordings on the device." in "\n".join(lines)
    assert "only unsynced recordings" not in "\n".join(lines)


def test_run_plaud_list_json() -> None:
    fake = FakeClient(recordings=[recording()])
    lines: list[str] = []
    rc = run_plaud_list(PlaudListArgs(as_json=True), print_fn=lines.append, client=fake)
    assert rc == 0
    payload = json.loads("\n".join(lines))
    assert payload[0]["id"] == "1775583902"
    assert payload[0]["asr_size"] == ASR_6S


def test_run_plaud_list_device_error() -> None:
    fake = FakeClient(error=PlaudError("the Plaud Note is unreachable", hint="is it on?"))
    lines: list[str] = []
    rc = run_plaud_list(PlaudListArgs(), print_fn=lines.append, client=fake)
    assert rc == 1
    assert "error: the Plaud Note is unreachable" in "\n".join(lines)
    assert "hint: is it on?" in "\n".join(lines)


def test_run_plaud_list_error_without_hint() -> None:
    fake = FakeClient(error=PlaudError("plaude failed with exit code 3: boom"))
    lines: list[str] = []
    rc = run_plaud_list(PlaudListArgs(), print_fn=lines.append, client=fake)
    assert rc == 1
    assert "error: plaude failed with exit code 3: boom" in "\n".join(lines)
    assert "hint:" not in "\n".join(lines)


def test_run_plaud_list_not_installed(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(plaud_client, "find_plaud", lambda: None)
    lines: list[str] = []
    rc = run_plaud_list(PlaudListArgs(), print_fn=lines.append, client=None)
    assert rc == 2
    assert "error: the plaude CLI is not installed" in "\n".join(lines)
    assert "hint:" in "\n".join(lines)


def test_run_plaud_list_invalid_backend() -> None:
    lines: list[str] = []
    rc = run_plaud_list(PlaudListArgs(backend="modem"), print_fn=lines.append, client=FakeClient())
    assert rc == 2
    assert "unknown backend" in "\n".join(lines)


def test_run_plaud_list_mount_requires_usb() -> None:
    lines: list[str] = []
    rc = run_plaud_list(
        PlaudListArgs(backend="ble", mount="/mnt/p"), print_fn=lines.append, client=FakeClient()
    )
    assert rc == 2
    assert "--mount is only used with --backend usb" in "\n".join(lines)
