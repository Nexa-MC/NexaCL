import json
import re
import unittest

import builtin_styles


class BuiltinStylesTests(unittest.TestCase):
    def test_generated_styles_are_current(self) -> None:
        self.assertEqual(0, builtin_styles.main(["--check"]))

    def test_every_accent_defines_every_shade(self) -> None:
        shades = set(builtin_styles.PALETTES["teal"])
        for accent in builtin_styles.ACCENTS:
            self.assertEqual(shades, set(builtin_styles.PALETTES[accent]), accent)
            for value in builtin_styles.PALETTES[accent].values():
                self.assertRegex(value, r"^[0-9a-f]{6}$")

    def test_accent_rules_follow_their_rule_for_every_choice(self) -> None:
        generated = builtin_styles.generate()["main.nss"]
        for accent in builtin_styles.ACCENTS:
            self.assertIn(f'@when option(appearance.accent) = "{accent}" {{ #LaunchButton', generated)
        self.assertNotRegex(generated, re.compile(r"accent\("))

    def test_manifest_lists_generated_styles_and_accent_choices(self) -> None:
        manifest = json.loads((builtin_styles.OUTPUT.parent / "theme.json").read_text(encoding="utf-8"))
        self.assertEqual(sorted("styles/" + name for name in builtin_styles.generate()), sorted(manifest["styles"]))
        accent = next(option for option in manifest["options"] if option["id"] == "appearance.accent")
        self.assertEqual(builtin_styles.ACCENTS, [choice["value"] for choice in accent["choices"]])
        self.assertEqual("teal", accent["default"])


if __name__ == "__main__":
    unittest.main()
