"""Tests for the Plaud Note client and the ``transcribe plaud`` flow.

All plaude invocations go through an injected fake runner, so the suite is
fully offline; the JSON payloads mirror what ``plaude files list --output
json`` actually prints (see the plaude-cli user guide).
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

import pytest

from transcribe.plaud import client as plaud_client
from transcribe.plaud import plaud as plaud_flow
from transcribe.plaud.client import (
    PlaudClient,
    PlaudError,
    Recording,
    describe_failure,
    find_plaud,
    format_bytes,
    format_duration,
    is_downloaded,
    parse_recordings,
)
from transcribe.plaud.plaud import (
    PlaudDownloadArgs,
    PlaudListArgs,
    format_recording,
    format_selection_row,
    parse_selection,
    resolve_recordings_dir,
    run_plaud_download,
    run_plaud_list,
)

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
    def __init__(
        self,
        recordings: list[Recording] | None = None,
        error: Exception | None = None,
        download_error: Exception | None = None,
        downloads: dict[str, bool] | None = None,
    ):
        self.calls: list[tuple[str, str | None]] = []
        self.recordings = recordings or []
        self.error = error
        self.download_error = download_error
        # id -> exception to raise on that download (or True for success)
        self.downloads = downloads or {}
        self.downloaded: list[str] = []

    def list_recordings(self, backend: str = "ble", mount: str | None = None):
        self.calls.append((backend, mount))
        if self.error:
            raise self.error
        return self.recordings

    def download_recording(
        self,
        rec_id: str,
        dest_dir,
        backend: str = "ble",
        mount: str | None = None,
    ):
        self.downloaded.append(rec_id)
        outcome = self.downloads.get(rec_id, True)
        if outcome is not True:
            raise outcome
        if self.download_error is not None:
            raise self.download_error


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


# -- is_downloaded / default_stream_runner ----------------------------------------


def test_is_downloaded(tmp_path) -> None:
    assert is_downloaded(tmp_path, "123") is False
    (tmp_path / "123.asr").write_bytes(b"o")
    assert is_downloaded(tmp_path, "123") is True
    (tmp_path / "123.asr").unlink()
    (tmp_path / "123.wav").write_bytes(b"w")
    assert is_downloaded(str(tmp_path), "123") is True  # str path works too


def test_default_stream_runner() -> None:
    assert plaud_client.default_stream_runner([sys.executable, "-c", "pass"]) == 0
    assert (
        plaud_client.default_stream_runner([sys.executable, "-c", "import sys; sys.exit(3)"]) == 3
    )
    assert plaud_client.default_stream_runner(["transcribe-definitely-not-a-real-binary"]) == 1


# -- download_recording (PlaudClient) ---------------------------------------------


def test_download_recording_builds_command() -> None:
    seen: list[list[str]] = []

    def stream(cmd):
        seen.append(list(cmd))
        return 0

    client = PlaudClient(plaude="/opt/plaude", stream_runner=stream)
    client.download_recording("123", "/tmp/recs")
    assert seen[0] == [
        "/opt/plaude",
        "--backend",
        "ble",
        "files",
        "pull-one",
        "123",
        "-o",
        "/tmp/recs",
    ]
    client.download_recording("123", "/tmp/recs", backend="usb", mount="/mnt/p")
    assert seen[1] == [
        "/opt/plaude",
        "--backend",
        "usb",
        "--mount",
        "/mnt/p",
        "files",
        "pull-one",
        "123",
        "-o",
        "/tmp/recs",
    ]


def test_download_recording_unknown_backend() -> None:
    client = PlaudClient(plaude="plaude", stream_runner=lambda cmd: 0)
    with pytest.raises(PlaudError, match="unknown plaude backend"):
        client.download_recording("123", "/tmp/recs", backend="modem")


def test_download_recording_maps_error_codes() -> None:
    client = PlaudClient(plaude="plaude", stream_runner=lambda cmd: 69)
    with pytest.raises(PlaudError, match="unreachable"):
        client.download_recording("123", "/tmp/recs")
    client = PlaudClient(plaude="plaude", stream_runner=lambda cmd: 77)
    with pytest.raises(PlaudError, match="auth token"):
        client.download_recording("123", "/tmp/recs")


def test_download_recording_default_stream_runner(tmp_path) -> None:
    # no stream_runner injected: the real one runs the command; the python
    # interpreter rejects plaude's arguments and exits non-zero
    client = PlaudClient(plaude=sys.executable)
    with pytest.raises(PlaudError, match="exit code"):
        client.download_recording("123", tmp_path)


# -- parse_selection ------------------------------------------------------------------


@pytest.mark.parametrize("raw", ["", "   ", "d", "DEFAULT", ",, ", " ,"])
def test_parse_selection_default(raw: str) -> None:
    assert parse_selection(raw, 3) is None


@pytest.mark.parametrize("raw", ["a", "all", "ALL"])
def test_parse_selection_all(raw: str) -> None:
    assert parse_selection(raw, 3) == [1, 2, 3]


@pytest.mark.parametrize(
    ("raw", "expected"),
    [
        ("1", [1]),
        ("1,3", [1, 3]),
        ("1 3", [1, 3]),
        ("3, 1", [1, 3]),
        ("1,1,2", [1, 2]),
        ("2  4", [2, 4]),
    ],
)
def test_parse_selection_numbers(raw: str, expected: list[int]) -> None:
    assert parse_selection(raw, 5) == expected


@pytest.mark.parametrize("raw", ["0", "6", "-1", "x", "1,x", "1.5"])
def test_parse_selection_invalid(raw: str) -> None:
    with pytest.raises(ValueError):
        parse_selection(raw, 5)


# -- resolve_recordings_dir -------------------------------------------------------------


def test_resolve_recordings_dir_explicit() -> None:
    directory, persist = resolve_recordings_dir("/custom/dir")
    assert directory == Path("/custom/dir")
    assert persist is False


def test_resolve_recordings_dir_saved_state() -> None:
    directory, persist = resolve_recordings_dir(None, state={"recordings_dir": "/saved"})
    assert directory == Path("/saved")
    assert persist is False
    # a non-string recordings_dir is ignored (falls back to the default path)
    assert resolve_recordings_dir(None, state={"recordings_dir": 5}) == (
        plaud_flow.default_recordings_dir(),
        True,
    )


def test_resolve_recordings_dir_non_interactive_default(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(plaud_flow, "load_state", lambda *a, **kw: None)
    assert resolve_recordings_dir(None, input_fn=None) == (
        plaud_flow.default_recordings_dir(),
        True,
    )


def test_resolve_recordings_dir_prompts(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(plaud_flow, "load_state", lambda *a, **kw: None)
    default = plaud_flow.default_recordings_dir()
    lines: list[str] = []
    assert resolve_recordings_dir(None, print_fn=lines.append, input_fn=lambda p: "") == (
        default,
        True,
    )
    assert resolve_recordings_dir(None, print_fn=lines.append, input_fn=lambda p: "/custom") == (
        Path("/custom"),
        True,
    )
    assert any("First run" in line for line in lines)

    def eof_input(prompt: str) -> str:
        raise EOFError

    assert resolve_recordings_dir(None, print_fn=lines.append, input_fn=eof_input) == (
        default,
        True,
    )
    assert any("No interactive input" in line for line in lines)


# -- format_selection_row ----------------------------------------------------------------


def test_format_selection_row() -> None:
    row = format_selection_row(3, recording(), downloaded=False)
    assert row.startswith(" 3  1775583902")
    assert "[downloaded]" not in row
    marked = format_selection_row(3, recording(), downloaded=True)
    assert marked.endswith("[downloaded]")


# -- run_plaud_download -------------------------------------------------------------------


def _dl_args(tmp_path, **kwargs) -> PlaudDownloadArgs:
    kwargs.setdefault("dir", str(tmp_path / "recs"))
    return PlaudDownloadArgs(**kwargs)


def _three() -> list[Recording]:
    return [
        recording(id="100"),
        recording(id="200", t=1775589180, asr=ASR_64S),
        recording(id="300", t=1775589501),
    ]


def test_run_plaud_download_invalid_backend() -> None:
    lines: list[str] = []
    assert (
        run_plaud_download(
            PlaudDownloadArgs(backend="modem"), print_fn=lines.append, client=FakeClient()
        )
        == 2
    )
    assert "unknown backend" in "\n".join(lines)


def test_run_plaud_download_mount_requires_usb() -> None:
    lines: list[str] = []
    assert (
        run_plaud_download(
            PlaudDownloadArgs(backend="ble", mount="/mnt/p"),
            print_fn=lines.append,
            client=FakeClient(),
        )
        == 2
    )
    assert "--mount is only used with --backend usb" in "\n".join(lines)


def test_run_plaud_download_not_installed(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(plaud_client, "find_plaud", lambda: None)
    lines: list[str] = []
    rc = run_plaud_download(_dl_args(tmp_path), print_fn=lines.append, client=None)
    assert rc == 2
    assert "error: the plaude CLI is not installed" in "\n".join(lines)
    assert "hint:" in "\n".join(lines)


def test_run_plaud_download_list_error(tmp_path) -> None:
    fake = FakeClient(error=PlaudError("the Plaud Note is unreachable", hint="is it on?"))
    lines: list[str] = []
    assert run_plaud_download(_dl_args(tmp_path), print_fn=lines.append, client=fake) == 1
    text = "\n".join(lines)
    assert "error: the Plaud Note is unreachable" in text
    assert "hint: is it on?" in text


def test_run_plaud_download_empty_listing(tmp_path) -> None:
    lines: list[str] = []
    assert run_plaud_download(_dl_args(tmp_path), print_fn=lines.append, client=FakeClient()) == 0
    assert "No recordings on the device." in "\n".join(lines)
    assert "only unsynced recordings" in "\n".join(lines)


def test_run_plaud_download_enter_selects_pending(tmp_path) -> None:
    fake = FakeClient(recordings=_three())
    rec_dir = tmp_path / "recs"
    rec_dir.mkdir(parents=True)
    (rec_dir / "200.wav").write_bytes(b"w")  # recording 200 is done already
    lines: list[str] = []
    rc = run_plaud_download(
        _dl_args(tmp_path), print_fn=lines.append, client=fake, input_fn=lambda p: ""
    )
    text = "\n".join(lines)
    assert rc == 0
    assert fake.downloaded == ["100", "300"]
    assert "Recordings will be saved to" in text and str(rec_dir) in text
    assert "[downloaded]" in text  # 200 is marked in the table
    assert "Saved 2 recording(s) to" in text


def test_run_plaud_download_selection_numbers(tmp_path) -> None:
    fake = FakeClient(recordings=_three())
    lines: list[str] = []
    rc = run_plaud_download(
        _dl_args(tmp_path), print_fn=lines.append, client=fake, input_fn=lambda p: "2,3"
    )
    assert rc == 0
    assert fake.downloaded == ["200", "300"]


def test_run_plaud_download_selection_all_including_done(tmp_path) -> None:
    fake = FakeClient(recordings=_three())
    (tmp_path / "recs").mkdir(parents=True)
    (tmp_path / "recs" / "100.asr").write_bytes(b"o")
    lines: list[str] = []
    rc = run_plaud_download(
        _dl_args(tmp_path), print_fn=lines.append, client=fake, input_fn=lambda p: "all"
    )
    text = "\n".join(lines)
    assert rc == 0
    assert fake.downloaded == ["200", "300"]
    assert "100 already downloaded; skipping" in text


def test_run_plaud_download_invalid_selection_loops(tmp_path) -> None:
    fake = FakeClient(recordings=_three())
    answers = iter(["banana", "0", "1"])
    lines: list[str] = []
    rc = run_plaud_download(
        _dl_args(tmp_path), print_fn=lines.append, client=fake, input_fn=lambda p: next(answers)
    )
    text = "\n".join(lines)
    assert rc == 0
    assert fake.downloaded == ["100"]
    assert text.count("Invalid selection") == 2


def test_run_plaud_download_selection_eof(tmp_path) -> None:
    fake = FakeClient(recordings=_three())

    def eof_input(prompt: str) -> str:
        raise EOFError

    lines: list[str] = []
    rc = run_plaud_download(
        _dl_args(tmp_path), print_fn=lines.append, client=fake, input_fn=eof_input
    )
    assert rc == 0
    assert fake.downloaded == ["100", "200", "300"]
    assert "No interactive input" in "\n".join(lines)


def test_run_plaud_download_yes_skips_prompt(tmp_path) -> None:
    fake = FakeClient(recordings=_three())

    def no_prompt(prompt: str) -> str:
        raise AssertionError("must not prompt with --yes")

    lines: list[str] = []
    rc = run_plaud_download(
        _dl_args(tmp_path, yes=True), print_fn=lines.append, client=fake, input_fn=no_prompt
    )
    assert rc == 0
    assert fake.downloaded == ["100", "200", "300"]


def test_run_plaud_download_non_interactive(tmp_path) -> None:
    fake = FakeClient(recordings=_three())
    lines: list[str] = []
    rc = run_plaud_download(_dl_args(tmp_path), print_fn=lines.append, client=fake, input_fn=None)
    assert rc == 0
    assert fake.downloaded == ["100", "200", "300"]
    assert "Which recordings" not in "\n".join(lines)


def test_run_plaud_download_all_already_done(tmp_path) -> None:
    fake = FakeClient(recordings=_three())
    rec_dir = tmp_path / "recs"
    rec_dir.mkdir(parents=True)
    for rec in _three():
        (rec_dir / f"{rec.id}.wav").write_bytes(b"w")

    def no_prompt(prompt: str) -> str:
        raise AssertionError("must not prompt when nothing is pending")

    lines: list[str] = []
    rc = run_plaud_download(
        _dl_args(tmp_path), print_fn=lines.append, client=fake, input_fn=no_prompt
    )
    text = "\n".join(lines)
    assert rc == 0
    assert fake.downloaded == []
    assert text.count("[downloaded]") == 3
    assert "Nothing to download." in text


def test_run_plaud_download_failure_continues_and_exits_1(tmp_path) -> None:
    fake = FakeClient(
        recordings=_three(),
        downloads={"200": PlaudError("the Plaud Note is unreachable", hint="is it on?")},
    )
    lines: list[str] = []
    rc = run_plaud_download(
        _dl_args(tmp_path), print_fn=lines.append, client=fake, input_fn=lambda p: ""
    )
    text = "\n".join(lines)
    assert rc == 1
    assert fake.downloaded == ["100", "200", "300"]  # 200 was attempted
    assert "error: the Plaud Note is unreachable" in text
    assert "hint: is it on?" in text
    assert "1 download(s) failed" in text


def test_run_plaud_download_mkdir_error(tmp_path) -> None:
    blocker = tmp_path / "afile"
    blocker.write_text("x")
    lines: list[str] = []
    rc = run_plaud_download(
        _dl_args(tmp_path, dir=str(blocker / "recs")), print_fn=lines.append, client=FakeClient()
    )
    assert rc == 2
    assert "cannot create recordings directory" in "\n".join(lines)


def test_run_plaud_download_first_run_prompt_persists_default(
    tmp_path, monkeypatch: pytest.MonkeyPatch
) -> None:
    saved: dict = {}
    monkeypatch.setattr(plaud_flow, "load_state", lambda *a, **kw: None)
    monkeypatch.setattr(
        plaud_flow, "default_recordings_dir", lambda: tmp_path / "Docs" / "transcribe"
    )
    monkeypatch.setattr(plaud_flow, "save_state", lambda d, **kw: saved.update(dir=d) or {})
    fake = FakeClient(recordings=_three())
    lines: list[str] = []
    rc = run_plaud_download(
        PlaudDownloadArgs(), print_fn=lines.append, client=fake, input_fn=lambda p: ""
    )
    assert rc == 0
    assert saved == {"dir": tmp_path / "Docs" / "transcribe"}
    assert "First run" in "\n".join(lines)
    assert fake.downloaded == ["100", "200", "300"]


def test_run_plaud_download_first_run_custom_dir(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    saved: dict = {}
    monkeypatch.setattr(plaud_flow, "load_state", lambda *a, **kw: None)
    monkeypatch.setattr(plaud_flow, "save_state", lambda d, **kw: saved.update(dir=d) or {})
    custom = tmp_path / "custom" / "recordings"
    fake = FakeClient(recordings=_three())
    answers = iter([str(custom), ""])  # directory prompt, then selection prompt
    rc = run_plaud_download(
        PlaudDownloadArgs(),
        print_fn=lambda *a: None,
        client=fake,
        input_fn=lambda p: next(answers),
    )
    assert rc == 0
    assert saved == {"dir": custom}
    assert custom.is_dir()  # the directory was created


def test_run_plaud_download_saved_state_is_used(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    saved_dir = tmp_path / "saved"
    saved_dir.mkdir(parents=True)
    (saved_dir / "100.wav").write_bytes(b"w")
    monkeypatch.setattr(
        plaud_flow, "load_state", lambda *a, **kw: {"recordings_dir": str(saved_dir)}
    )

    def no_save(*args, **kwargs):
        raise AssertionError("must not re-save an existing choice")

    monkeypatch.setattr(plaud_flow, "save_state", no_save)
    fake = FakeClient(recordings=_three())
    lines: list[str] = []
    rc = run_plaud_download(
        PlaudDownloadArgs(), print_fn=lines.append, client=fake, input_fn=lambda p: ""
    )
    text = "\n".join(lines)
    assert rc == 0
    assert str(saved_dir) in text
    assert "First run" not in text  # the directory prompt is skipped
    assert fake.downloaded == ["200", "300"]  # 100 is already there
