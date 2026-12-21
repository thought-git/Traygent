use windows_sys::Win32::System::SystemInformation::GetTickCount64;

/// Monotonic millisecond clock based on Windows GetTickCount64().
/// Immune to wall-clock adjustments forward or backward.
pub fn monotonic_tick_ms() -> u64 {
    unsafe { GetTickCount64() }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub struct Deadline {
    tick_ms: u64,
}

impl Deadline {
    pub fn from_tick_ms(tick_ms: u64) -> Self {
        Self { tick_ms }
    }

    pub fn after_ms(duration_ms: u64) -> Self {
        Self {
            tick_ms: monotonic_tick_ms().saturating_add(duration_ms),
        }
    }

    pub fn tick_ms(self) -> u64 {
        self.tick_ms
    }

    pub fn remaining_ms(self) -> u64 {
        self.tick_ms.saturating_sub(monotonic_tick_ms())
    }

    pub fn is_expired(self) -> bool {
        monotonic_tick_ms() >= self.tick_ms
    }

    pub fn min(self, other: Deadline) -> Deadline {
        if self.tick_ms <= other.tick_ms {
            self
        } else {
            other
        }
    }
}
