"""Write a short plain-text summary of the CI run: step outcomes, build errors, failed tests."""
import glob
import os
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}

print(f"branch: {os.environ.get('BRANCH')}  sha: {os.environ.get('GITHUB_SHA', '')[:7]}"
      f"  run: {os.environ.get('GITHUB_RUN_NUMBER')}")
print(f"build: {os.environ.get('BUILD_OUTCOME') or 'skipped'}"
      f"  test: {os.environ.get('TEST_OUTCOME') or 'skipped'}")

if os.environ.get("BUILD_OUTCOME") == "failure" and os.path.exists("/tmp/build.log"):
    errors = [l.rstrip() for l in open("/tmp/build.log", errors="replace") if ": error " in l]
    print(f"\nbuild errors ({len(errors)}):")
    for line in dict.fromkeys(errors):
        print(line[-400:])

for path in glob.glob("**/TestResults/*.trx", recursive=True):
    root = ET.parse(path).getroot()
    c = root.find(".//t:ResultSummary/t:Counters", NS)
    if c is not None:
        print(f"\ntests: total={c.get('total')} passed={c.get('passed')} failed={c.get('failed')}")
    for r in root.findall(".//t:UnitTestResult[@outcome='Failed']", NS):
        print(f"\nFAILED {r.get('testName')}")
        msg = r.find(".//t:ErrorInfo/t:Message", NS)
        st = r.find(".//t:ErrorInfo/t:StackTrace", NS)
        if msg is not None and msg.text:
            print("  " + "\n  ".join(msg.text.strip().splitlines()[:12]))
        if st is not None and st.text:
            print("  at " + "\n  at ".join(l.strip() for l in st.text.strip().splitlines()[:2]))
