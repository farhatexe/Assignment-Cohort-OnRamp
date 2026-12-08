"""Unit tests for the autoscaler's decisions (no Docker needed): python -m unittest discover scripts"""
import unittest

from autoscale import Autoscaler, Policy, wanted_workers

POLICY = Policy(min_workers=1, max_workers=8, jobs_per_worker=100, cooldown_seconds=60)


class WantedWorkersTests(unittest.TestCase):
    def test_one_worker_per_100_ready_jobs_within_the_limits(self):
        self.assertEqual(1, wanted_workers(0, POLICY))      # never below min
        self.assertEqual(1, wanted_workers(1, POLICY))
        self.assertEqual(1, wanted_workers(100, POLICY))
        self.assertEqual(2, wanted_workers(101, POLICY))
        self.assertEqual(7, wanted_workers(624, POLICY))
        self.assertEqual(8, wanted_workers(5000, POLICY))   # never above max


class AutoscalerTests(unittest.TestCase):
    def test_scales_up_at_once(self):
        scaler = Autoscaler(POLICY, current=1)
        self.assertEqual(7, scaler.decide(624, now=0))

    def test_scales_down_only_after_the_cooldown(self):
        scaler = Autoscaler(POLICY, current=7)
        self.assertEqual(7, scaler.decide(0, now=0))     # cooldown starts
        self.assertEqual(7, scaler.decide(0, now=59))
        self.assertEqual(1, scaler.decide(0, now=60))    # cooldown over

    def test_a_short_dip_does_not_scale_down(self):
        scaler = Autoscaler(POLICY, current=4)
        scaler.decide(0, now=0)                          # queue empty between two crawls
        self.assertEqual(4, scaler.decide(400, now=30))  # next crawl: still 4, cooldown cancelled
        self.assertEqual(4, scaler.decide(0, now=60))    # a new cooldown starts here
        self.assertEqual(4, scaler.decide(0, now=100))

    def test_scales_down_to_the_most_needed_during_the_cooldown(self):
        scaler = Autoscaler(POLICY, current=8)
        scaler.decide(150, now=0)                        # wants 2
        scaler.decide(250, now=30)                       # wants 3
        self.assertEqual(3, scaler.decide(50, now=60))   # 3, not 1


if __name__ == "__main__":
    unittest.main()
