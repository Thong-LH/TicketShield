"""Adversarial slow/pre-loaded stealth bot and raw HTTP API bot regression tests for ONNX v2."""

import os
import sys
import unittest

import numpy as np
import onnxruntime as ort

CURRENT_DIR = os.path.dirname(os.path.abspath(__file__))
AIENGINE_DIR = os.path.abspath(os.path.join(CURRENT_DIR, ".."))
ONNX_PATH = os.path.join(AIENGINE_DIR, "models", "anti_bot_model_v2.onnx")


def _score(session: ort.InferenceSession, vector: list[float]) -> float:
    input_name = session.get_inputs()[0].name
    arr = np.asarray([vector], dtype=np.float32)
    outputs = session.run(None, {input_name: arr})
    return float(outputs[1][0, 1])


class TestAdversarialSlowBots(unittest.TestCase):
    """Dam bao mo hinh ONNX v2 chan duoc bot cho san va bot API cham ma khong chan oan nguoi dung Brave."""

    @classmethod
    def setUpClass(cls) -> None:
        if not os.path.exists(ONNX_PATH):
            raise FileNotFoundError(f"Missing ONNX model at {ONNX_PATH}")
        cls.session = ort.InferenceSession(ONNX_PATH)

    def test_incident2_slow_preloaded_stealth_bot_blocked(self) -> None:
        # [is_wd, vgpu, proto, canvas, std_dev, ua_match, net_inc, ttc, burst, hold, overlap]
        risk = _score(self.session, [1.0, 0.0, 1.0, 0.0, -1.0, 0.0, 0.0, 7.56, 2.0, 1.0, 18.0])
        self.assertGreaterEqual(risk, 0.75, f"Slow stealth bot scored {risk:.4f} < 0.75")

    def test_slow_stealth_masked_webdriver_prototype_tampered_blocked(self) -> None:
        risk = _score(self.session, [0.0, 0.0, 1.0, 0.0, -1.0, 0.0, 0.0, 15.0, 1.0, 1.0, 2.0])
        self.assertGreaterEqual(risk, 0.75, f"Masked-webdriver prototype bot scored {risk:.4f} < 0.75")

    def test_slow_webdriver_low_burst_never_allowed(self) -> None:
        risk = _score(self.session, [1.0, 0.0, 0.0, 0.0, 65.0, 0.0, 0.0, 12.0, 1.0, 1.0, 1.0])
        self.assertGreaterEqual(risk, 0.55, f"Slow webdriver bot scored {risk:.4f} < 0.55 (Allow leak)")

    def test_slow_raw_http_api_bot_blocked(self) -> None:
        risk = _score(self.session, [-1.0, -1.0, -1.0, -1.0, -1.0, 1.0, 1.0, 6.0, 1.0, 0.0, 0.0])
        self.assertGreaterEqual(risk, 0.75, f"Slow raw API bot scored {risk:.4f} < 0.75")

    def test_slow_multi_tab_scalper_cluster_never_allowed(self) -> None:
        risk = _score(self.session, [0.0, 0.0, 0.0, 0.0, 35.0, 0.0, 0.0, 10.0, 2.0, 6.0, 8.0])
        self.assertGreaterEqual(risk, 0.75, f"Multi-tab scalper cluster scored {risk:.4f} < 0.75")

    def test_brave_farbling_human_stays_allowed(self) -> None:
        risk = _score(self.session, [0.0, 0.0, 0.0, 1.0, 165.0, 0.0, 0.0, 14.5, 1.0, 0.0, 0.0])
        self.assertLess(risk, 0.35, f"Brave Farbling human falsely flagged: {risk:.4f}")

    def test_brave_farbling_human_single_retry_stays_allowed(self) -> None:
        risk = _score(self.session, [0.0, 0.0, 0.0, 1.0, 140.0, 0.0, 0.0, 11.0, 1.0, 1.0, 1.0])
        self.assertLess(risk, 0.35, f"Brave Farbling human retry falsely flagged: {risk:.4f}")


if __name__ == "__main__":
    unittest.main()
