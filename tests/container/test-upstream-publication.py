#!/usr/bin/env python3
import copy
import hashlib
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from upstream_publication import POLICY, evaluate


class PublicationTests(unittest.TestCase):
    def setUp(self):
        self.policy = json.loads(POLICY.read_text())
        self.glibc = {"Name": "glibc", "Version": "2.38", "Release": "21.azl3", "Arch": "x86_64",
                      "SrcName": "glibc", "SrcVersion": "2.38", "SrcRelease": "21.azl3"}

    def report(self, packages, family="azurelinux", version="3.0"):
        return {"Metadata": {"ImageID": "fixture", "OS": {"Family": family, "Name": version}},
                "Results": [{"Class": "os-pkgs", "Type": family, "Packages": packages}]}

    def test_known_build(self):
        result = evaluate(self.report([self.glibc]), self.policy)
        self.assertEqual("hold", result["decision"])
        self.assertEqual("affected", result["packages"][0]["disposition"])
        self.assertEqual(3, len(result["packages"][0]["advisories"]))

    def test_unreviewed_evr_arch_source_and_subpackage(self):
        for field, value in (("Epoch", 1), ("Release", "22.azl3"), ("Arch", "aarch64"),
                             ("SrcName", "other-source"), ("SrcEpoch", 2), ("SrcVersion", "2.39"),
                             ("Name", "glibc-new-split-package")):
            with self.subTest(field=field):
                result = evaluate(self.report([{**self.glibc, field: value}]), self.policy)
                self.assertEqual("hold", result["decision"])
                self.assertEqual("needs-re-evaluation", result["packages"][0]["disposition"])

    def test_unreviewed_os_holds(self):
        for family, version in (("azurelinux", "4.0"), ("different-os", "3.0")):
            self.assertEqual("hold", evaluate(self.report([self.glibc], family, version), self.policy)["decision"])

    def test_photon_glibc_split_package(self):
        package = {**self.glibc, "Name": "glibc-libs", "Version": "2.43", "Release": "7.ph5",
                   "SrcVersion": "2.43", "SrcRelease": "7.ph5"}
        result = evaluate(self.report([package], "photon", "5.0"), self.policy)
        self.assertEqual("affected", result["packages"][0]["disposition"])

    def test_verified_fix_is_exact_and_advisory_specific(self):
        glibc_rule = self.policy[0]["packages"][0]
        glibc_rule["reviewed"][0]["disposition"] = "verified-fixed"
        glibc_rule["reviewed"][0]["fixedAdvisories"] = list(glibc_rule["advisories"])
        glibc_rule["reviewed"][0]["evidence"] = ["https://example.invalid/test-only-attestation"]
        result = evaluate(self.report([self.glibc]), self.policy)
        self.assertEqual("clear", result["decision"])
        self.assertEqual("verified-fixed", result["packages"][0]["disposition"])
        self.assertEqual("hold", evaluate(self.report([{**self.glibc, "Epoch": 1}]), self.policy)["decision"])
        glibc_rule["advisories"].append("CVE-2099-99999")
        new_advisory = evaluate(self.report([self.glibc]), self.policy)
        self.assertEqual("hold", new_advisory["decision"])
        self.assertEqual("needs-re-evaluation", new_advisory["packages"][0]["disposition"])
        glibc_rule["reviewed"][0]["evidence"] = []
        with self.assertRaises(ValueError):
            evaluate(self.report([self.glibc]), self.policy)

    def test_malformed_or_empty_inputs_fail_closed(self):
        invalid = copy.deepcopy(self.policy)
        invalid[0]["packages"][0]["reviewed"][0]["disposition"] = "accepted-risk"
        invalid_cves = copy.deepcopy(self.policy)
        invalid_cves[0]["packages"][0]["advisories"] = "CVE-2026-100290"
        for policy in ([], [{}], invalid, invalid_cves, self.policy + self.policy):
            with self.assertRaises((ValueError, KeyError)):
                evaluate(self.report([self.glibc]), policy)
        with self.assertRaises(ValueError):
            evaluate(self.report([]), self.policy)

    def test_removal_requires_image_bound_verified_native_inventory(self):
        package = {**self.glibc, "Name": "unrelated", "SrcName": "unrelated"}
        with tempfile.TemporaryDirectory() as directory:
            report = Path(directory, "scan.json")
            receipt = Path(directory, "coverage.json")
            report.write_text(json.dumps(self.report([package])))
            proof = {"imageID": "fixture", "vulnerabilitySHA256": hashlib.sha256(report.read_bytes()).hexdigest(),
                     "nativeRPMsVerified": True}
            for changes, expected in (({}, 0), ({"nativeRPMsVerified": False}, 1),
                                      ({"imageID": "other"}, 2), ({"vulnerabilitySHA256": "other"}, 2)):
                receipt.write_text(json.dumps({**proof, **changes}))
                args = [sys.executable, str(Path(__file__).with_name("upstream_publication.py")), report, receipt]
                completed = subprocess.run(args, capture_output=True, text=True)
                self.assertEqual(expected, completed.returncode, completed.stdout)
                self.assertIn("decision", json.loads(completed.stdout))


if __name__ == "__main__":
    unittest.main()
