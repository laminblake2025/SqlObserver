#!/usr/bin/env python3
"""Evaluate verified package builds against upstream advisories outside the distro feed."""
import hashlib
import json
import re
import sys
from pathlib import Path


POLICY = Path(__file__).resolve().parents[2] / "deploy/docker/upstream-advisories.json"


def validate_policy(policy):
    if not isinstance(policy, list) or not policy:
        raise ValueError("Empty or invalid upstream review policy.")
    def string_list(values):
        return isinstance(values, list) and bool(values) and all(isinstance(v, str) and v.strip() for v in values) and len(set(values)) == len(values)

    def cve_list(values):
        return string_list(values) and all(re.fullmatch(r"CVE-\d{4}-\d{4,}", v) for v in values)

    profiles = set()
    for profile in policy:
        identity = (profile["family"], profile["version"])
        if (not all(isinstance(v, str) and v.strip() for v in identity) or identity in profiles or
                not isinstance(profile["packages"], list) or not profile["packages"]):
            raise ValueError("Invalid or duplicate OS review profile.")
        profiles.add(identity)
        for rule in profile["packages"]:
            if (not isinstance(rule["source"], str) or not rule["source"].strip() or
                    not string_list(rule["binaries"]) or not cve_list(rule["advisories"]) or
                    not isinstance(rule["reviewed"], list) or not rule["reviewed"]):
                raise ValueError("Incomplete upstream package rule.")
            reviewed = set()
            for review in rule["reviewed"]:
                key = (review["nevra"], review["sourceEVR"])
                if (not all(isinstance(v, str) and v.strip() for v in key) or key in reviewed or
                        review["disposition"] not in {"affected", "verified-fixed"} or
                        not string_list(review["evidence"]) or not all(url.startswith("https://") for url in review["evidence"])):
                    raise ValueError(f"Invalid or duplicate review for {key}.")
                if review["disposition"] == "verified-fixed" and not cve_list(review.get("fixedAdvisories")):
                    raise ValueError(f"Missing fixed advisory evidence for {key}.")
                reviewed.add(key)


def evaluate(report, policy):
    validate_policy(policy)
    os = report["Metadata"]["OS"]
    receipt = {"imageID": report["Metadata"]["ImageID"], "os": os, "decision": "clear", "packages": []}
    packages = [p for row in report["Results"] if row["Class"] == "os-pkgs" and row["Type"] == os["Family"]
                for p in row.get("Packages", [])]
    if not packages:
        raise ValueError("Missing system package inventory.")
    profile = next((r for r in policy if (r["family"], r["version"]) == (os["Family"], os["Name"])), None)
    if profile is None:
        receipt.update(decision="hold", reason="OS profile needs re-evaluation")
        return receipt
    for rule in profile["packages"]:
        matching = [p for p in packages if p.get("SrcName") == rule["source"] or p["Name"] in rule["binaries"]]
        if not matching:
            receipt["packages"].append({"source": rule["source"], "advisories": rule["advisories"],
                                        "disposition": "absent"})
        for package in matching:
            nevra = (f"{package['Name']}-{package.get('Epoch') or 0}:{package['Version']}-"
                     f"{package['Release']}.{package['Arch']}")
            source_evr = (f"{package.get('SrcEpoch') or 0}:{package.get('SrcVersion', '')}-"
                          f"{package.get('SrcRelease', '')}")
            disposition = "needs-re-evaluation"
            evidence = []
            for review in rule["reviewed"]:
                if (package.get("SrcName") == rule["source"] and review["nevra"] == nevra
                        and review["sourceEVR"] == source_evr):
                    disposition = review["disposition"]
                    if disposition == "verified-fixed" and set(review["fixedAdvisories"]) != set(rule["advisories"]):
                        disposition = "needs-re-evaluation"
                    evidence = review["evidence"]
                    break
            receipt["packages"].append({"source": package.get("SrcName"), "sourceEVR": source_evr,
                                        "nevra": nevra, "advisories": rule["advisories"],
                                        "disposition": disposition, "evidence": evidence})
            if disposition != "verified-fixed":
                receipt["decision"] = "hold"
    return receipt


def main():
    if len(sys.argv) != 3:
        sys.exit("Usage: upstream_publication.py VULNERABILITIES_JSON COVERAGE_JSON")
    try:
        policy = POLICY.read_bytes()
        raw_report = Path(sys.argv[1]).read_bytes()
        report = json.loads(raw_report)
        coverage = json.loads(Path(sys.argv[2]).read_text())
        if (coverage["imageID"] != report["Metadata"]["ImageID"] or
                coverage["vulnerabilitySHA256"] != hashlib.sha256(raw_report).hexdigest()):
            raise ValueError("Native inventory evidence covers a different scan.")
        receipt = evaluate(report, json.loads(policy))
        if coverage["nativeRPMsVerified"] is not True:
            receipt.update(decision="hold", reason="Verified native RPM inventory required for publication.")
        receipt["policySHA256"] = hashlib.sha256(policy).hexdigest()
    except (AttributeError, KeyError, TypeError, ValueError, OSError) as error:
        print(json.dumps({"decision": "invalid-input", "reason": str(error)}, indent=2))
        return 2
    print(json.dumps(receipt, indent=2))
    return int(receipt["decision"] == "hold")


if __name__ == "__main__":
    sys.exit(main())
