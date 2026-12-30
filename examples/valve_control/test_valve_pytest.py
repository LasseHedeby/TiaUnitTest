"""Example code-first pytest suite for ValveControl using pytest-tiaut."""

from pathlib import Path

import pytest
from tiaut import Time, approx

VSMC_ARCHIVE = Path(__file__).parent / "demo_valve.vsmc.zip"


@pytest.mark.tiaut(
    vsmc=str(VSMC_ARCHIVE),
    cpu_type="S7_1500",
    dbs=["InstValve"],
)
@pytest.mark.parametrize(
    ("delay_s", "expect_fault"),
    [
        (1.0, False),
        (4.5, False),
        (5.1, True),
    ],
)
def test_valve_feedback_timeout(plc, delay_s: float, expect_fault: bool) -> None:
    plc.write(
        {
            '"InstValve".openCmd': True,
            '"InstValve".openedFeedback': False,
        }
    )
    plc.run_time(Time.seconds(delay_s))

    assert plc.read('"InstValve".faultActive') is expect_fault
    assert plc.read('"InstValve".valveOutput') is (not expect_fault)


@pytest.mark.tiaut(
    vsmc=str(VSMC_ARCHIVE),
    cpu_type="S7_1200_G2",
    dbs=["InstValve"],
)
def test_valve_reaches_open_position_on_s7_1200_g2(plc) -> None:
    plc.execute_step(
        writes={'"InstValve".openCmd': True, '"InstValve".openedFeedback': False},
        cycles=5,
    )
    assert plc.read('"InstValve".position') == approx(5.0, abs=0.01)

    plc.write({'"InstValve".openedFeedback': True})
    plc.wait_until('"InstValve".position', approx(100.0, abs=0.01), timeout="500ms", step_time="20ms")
    assert plc.read('"InstValve".faultActive') is False
