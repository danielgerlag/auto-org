from http.client import IncompleteRead
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, patch
from urllib.error import HTTPError, URLError

import studio_media


class WebDocsTests(unittest.TestCase):
    def test_links_use_redirect_destination_for_resolution_and_filtering(self):
        response = Mock()
        response.geturl.return_value = "https://docs.example.org/guide/index"
        response.headers = {"Content-Type": "text/html"}
        response.read.return_value = b"""
            <a href="next">Next</a>
            <a href="https://docs.example.org/overview">Overview</a>
            <a href="index">Current page</a>
            <a href="https://old.example.org/stale">Old site</a>
        """
        with patch.object(studio_media, "urlopen") as urlopen:
            urlopen.return_value.__enter__.return_value = response
            links = json.loads(studio_media.list_links("https://old.example.org/start"))
        self.assertEqual(links, [
            {"url": "https://docs.example.org/guide/next", "label": "Next"},
            {"url": "https://docs.example.org/overview", "label": "Overview"},
        ])

    def test_http_and_network_failures_return_tool_errors(self):
        url = "https://docs.example.org/missing"
        for tool in (studio_media.fetch_page, studio_media.list_links):
            with self.subTest(tool=tool.__name__), patch.object(studio_media, "urlopen") as urlopen:
                urlopen.side_effect = HTTPError(url, 404, "Not Found", None, None)
                result = json.loads(tool(url))
                self.assertEqual((result["error"], result["status"], result["url"]), ("HTTP_ERROR", 404, url))
                urlopen.side_effect = URLError("connection refused")
                self.assertEqual(json.loads(tool(url))["error"], "NETWORK_ERROR")

    def test_incomplete_response_is_not_treated_as_page_content(self):
        response = Mock(headers={"Content-Type": "text/html"})
        response.read.side_effect = IncompleteRead(b"<html>", 100)
        with patch.object(studio_media, "urlopen") as urlopen:
            urlopen.return_value.__enter__.return_value = response
            for tool in (studio_media.fetch_page, studio_media.list_links):
                with self.subTest(tool=tool.__name__):
                    self.assertEqual(json.loads(tool("https://docs.example.org/"))["error"], "NETWORK_ERROR")


class VoiceoverTests(unittest.TestCase):
    def test_foundry_voice_does_not_leak_into_say_fallback(self):
        with tempfile.TemporaryDirectory() as directory, \
             patch.dict(os.environ, {"MACOS_SAY_VOICE": "Samantha"}), \
             patch.object(studio_media, "_load_tts_config", return_value={"backend": "foundry", "endpoint": ""}), \
             patch.object(studio_media.shutil, "which", return_value="/usr/bin/say"), \
             patch.object(studio_media, "_run", side_effect=[(0, "", ""), (0, "", ""), (0, "2.0", "")]) as run:
            result = studio_media.render_voiceover(
                Path(directory), "scene_1", "Five words take two seconds",
                backend_override="foundry", voice_override="coral",
            )
        self.assertEqual((result["backend"], result["voice"]), ("macos_say", "Samantha"))
        self.assertEqual(run.call_args_list[0].args[0][:3], ["say", "-v", "Samantha"])

    def test_project_can_select_silence_when_foundry_is_configured(self):
        config = {"backend": "foundry", "endpoint": "https://tts.example.org"}
        with tempfile.TemporaryDirectory() as directory, \
             patch.object(studio_media, "_load_tts_config", return_value=config), \
             patch.object(studio_media, "_run", side_effect=[(0, "", ""), (0, "2.0", "")]):
            result = studio_media.render_voiceover(
                Path(directory), "scene_1", "Five words take two seconds", backend_override="silence",
            )
        self.assertEqual(result["backend"], "silence")

    def test_missing_foundry_endpoint_renders_timed_silence_without_local_tts(self):
        with tempfile.TemporaryDirectory() as directory, patch.dict(os.environ, {}, clear=True):
            root = Path(directory)
            bindings = root / "bindings"
            bindings.mkdir()
            (root / ".git").touch()
            (bindings / "aorg.dev.toml").write_text(
                '[tts]\nbackend = "foundry"\nendpoint = "${FOUNDRY_TTS_ENDPOINT}"\n',
                encoding="utf-8",
            )
            with patch.object(studio_media, "__file__", str(root / "recorder" / "studio_media.py")), \
                 patch.object(studio_media.shutil, "which", return_value=None), \
                 patch.object(studio_media, "_run", side_effect=[(0, "", ""), (0, "2.0", "")]) as run:
                self.assertEqual(studio_media._load_tts_config()["endpoint"], "")
                result = studio_media.render_voiceover(root, "scene_1", "Five words take two seconds")
            self.assertEqual((result["backend"], result["voice"], result["duration_sec"]), ("silence", "", 2.0))
            command = run.call_args_list[0].args[0]
            self.assertEqual(command[0], "ffmpeg")
            self.assertIn("anullsrc=channel_layout=stereo:sample_rate=44100", command)
            self.assertEqual(command[command.index("-t") + 1], "2.00")
