#!/usr/bin/env python3
"""
Checks of interop_peer.py's own rules on the width of a message's `epk` (see "The width of the epk"
there). No message is packed: a stand-in returns envelopes with coordinates of a chosen width.
run-python-leg.sh runs this before the matrix; it needs the leg's venv.
"""

import base64
import contextlib
import io
import json
import unittest

import interop_peer as peer


def b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def envelope(x: int, y: int, crv: str = "P-256") -> str:
    epk = {"kty": "EC", "crv": crv, "x": b64url(b"\x01" * x), "y": b64url(b"\x01" * y)}
    return json.dumps({"protected": b64url(json.dumps({"epk": epk}).encode())})


SHORT, FULL = envelope(31, 32), envelope(32, 32)


class Packer:
    """Returns the given envelopes in turn, then the last one again, and counts the calls."""

    def __init__(self, *envelopes):
        self.envelopes, self.calls = envelopes, 0

    def __call__(self):
        packed = self.envelopes[min(self.calls, len(self.envelopes) - 1)]
        self.calls += 1
        return packed, [packed]


def pack(packer, want, force_short_first=False):
    with contextlib.redirect_stderr(io.StringIO()) as said:
        return peer.pack_until_epk(packer, want, force_short_first), said.getvalue()


class EpkWidth(unittest.TestCase):
    def test_a_coordinate_below_the_width_is_short(self):
        for x, y, crv in ((31, 32, "P-256"), (32, 31, "P-256"), (47, 48, "P-384"), (66, 65, "P-521")):
            with self.subTest(x=x, y=y, crv=crv):
                self.assertIs(peer.describe_epk(envelope(x, y, crv))[1], True)

    def test_both_coordinates_at_the_width_are_full(self):
        for width, crv in ((32, "P-256"), (48, "P-384"), (66, "P-521")):
            with self.subTest(crv=crv):
                self.assertIs(peer.describe_epk(envelope(width, width, crv))[1], False)

    def test_a_coordinate_above_the_width_is_an_error_on_the_first_try(self):
        for x, y in ((33, 32), (32, 33), (33, 31)):
            for want in ("full", "short"):
                with self.subTest(x=x, y=y, want=want):
                    packer = Packer(envelope(x, y))
                    with self.assertRaisesRegex(ValueError, f"x {x} and y {y} of 32 bytes: longer than the curve allows"):
                        pack(packer, want)
                    self.assertEqual(packer.calls, 1)


class Tries(unittest.TestCase):
    CASES = (("full", peer.FULL_EPK_TRIES, SHORT, FULL), ("short", peer.SHORT_EPK_TRIES, FULL, SHORT))

    def test_the_last_try_counts(self):
        for want, limit, other, wanted in self.CASES:
            with self.subTest(want=want):
                packer = Packer(*[other] * (limit - 1), wanted)
                packed, said = pack(packer, want)
                self.assertEqual((packed, packer.calls), (wanted, limit))
                self.assertIn(f"after {limit} tries", said)

    def test_no_try_is_made_after_the_last(self):
        for want, limit, other, _ in self.CASES:
            with self.subTest(want=want):
                packer = Packer(other)
                with self.assertRaisesRegex(RuntimeError, f"in {limit} tries"):
                    pack(packer, want)
                self.assertEqual(packer.calls, limit)

    def test_a_forced_short_first_try_is_followed_by_a_full_one(self):
        packer = Packer(FULL, SHORT, FULL)
        packed, said = pack(packer, "full", force_short_first=True)
        self.assertEqual((packed, packer.calls), (FULL, 3))
        self.assertIn("after 2 tries", said)

    def test_an_envelope_without_an_ec_epk_is_packed_once(self):
        packer = Packer(json.dumps({"protected": b64url(b'{"epk": {"kty": "OKP", "crv": "X25519", "x": "AA"}}')}))
        pack(packer, "full", force_short_first=True)
        self.assertEqual(packer.calls, 1)


if __name__ == "__main__":
    unittest.main()
