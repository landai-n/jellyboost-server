import importlib.util
import json
import pathlib
import subprocess
import sys
import unittest

HERE = pathlib.Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("openapi_compat", HERE / "openapi-compat.py")
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)

FIX = HERE / "fixtures"


def load(name):
    return json.loads((FIX / name).read_text())


class CompatTests(unittest.TestCase):
    def test_identical(self):
        self.assertEqual(mod.find_breaking_changes(load("base.json"), load("base.json")), [])

    def test_additions_allowed(self):
        self.assertEqual(mod.find_breaking_changes(load("base.json"), load("head_compatible.json")), [])

    def test_breaking(self):
        out = "\n".join(mod.find_breaking_changes(load("base.json"), load("head_breaking.json")))
        self.assertIn("paths /Items/{id}: path removed", out)
        self.assertIn("paths /Users DELETE: operation removed", out)
        self.assertIn("schema User", out)
        self.assertIn("properties/Name: removed", out)  # property removed
        self.assertIn("/Age/type: changed", out)  # property type changed
        self.assertIn("new required parameter", out)
        self.assertIn("'Id' became required", out)
        self.assertIn("schema Gone: schema removed", out)

    def test_doc_changes_ignored(self):
        head = load("base.json")
        head["paths"]["/Users"]["get"]["summary"] = "changed"
        head["components"]["schemas"]["User"]["properties"]["Name"]["description"] = "changed"
        self.assertEqual(mod.find_breaking_changes(load("base.json"), head), [])

    def test_cli_exit_codes(self):
        script = str(HERE / "openapi-compat.py")
        ok = subprocess.run([sys.executable, script, str(FIX / "base.json"), str(FIX / "head_compatible.json")])
        bad = subprocess.run([sys.executable, script, str(FIX / "base.json"), str(FIX / "head_breaking.json")])
        self.assertEqual(ok.returncode, 0)
        self.assertEqual(bad.returncode, 1)


if __name__ == "__main__":
    unittest.main()
