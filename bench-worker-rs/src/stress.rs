use std::fmt;
use std::hint::black_box;
use std::num::NonZeroUsize;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::thread;
use std::time::{Duration, Instant};

#[cfg(target_arch = "x86_64")]
use std::arch::x86_64::{
    _mm_add_pd, _mm_mul_pd, _mm_set_pd, _mm_set1_pd, _mm_storeu_pd, _mm256_add_pd, _mm256_fmadd_pd,
    _mm256_mul_pd, _mm256_set_pd, _mm256_set1_pd, _mm256_storeu_pd,
};

const BATCH_ROUNDS: usize = 512;
const MULTIPLIER: f64 = 1.000_000_1;
const ADDEND: f64 = 0.5;
const SEED_MODULUS: u64 = 4096;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Isa {
    Avx2Fma,
    Avx,
    Sse2,
}

impl Isa {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Avx2Fma => "AVX2_FMA",
            Self::Avx => "AVX",
            Self::Sse2 => "SSE2",
        }
    }

    fn parse(name: &str) -> Result<Self, StressError> {
        match name {
            "AVX2_FMA" => Ok(Self::Avx2Fma),
            "AVX" => Ok(Self::Avx),
            "SSE2" => Ok(Self::Sse2),
            _ => Err(StressError::UnsupportedIsa(name.to_owned())),
        }
    }
}

impl fmt::Display for Isa {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str(self.as_str())
    }
}

#[derive(Debug)]
pub enum StressError {
    UnsupportedIsa(String),
    UnsupportedPlatform(&'static str),
    InvalidWindow,
}

impl fmt::Display for StressError {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::UnsupportedIsa(name) => {
                write!(formatter, "ISA {name} is not available on this CPU")
            }
            Self::UnsupportedPlatform(arch) => {
                write!(formatter, "ISA tiers are unavailable on platform {arch}")
            }
            Self::InvalidWindow => formatter.write_str("steady window exceeds run duration"),
        }
    }
}

impl std::error::Error for StressError {}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct StressResult {
    pub isa: Isa,
    pub elapsed: Duration,
    pub iterations: u64,
    pub steady_iterations: u64,
}

pub fn detect_isa() -> &'static str {
    best_isa().as_str()
}

#[cfg(target_arch = "x86_64")]
fn best_isa() -> Isa {
    if std::arch::is_x86_feature_detected!("avx2") && std::arch::is_x86_feature_detected!("fma") {
        Isa::Avx2Fma
    } else if std::arch::is_x86_feature_detected!("avx") {
        Isa::Avx
    } else {
        Isa::Sse2
    }
}

// The scalar kernel is numerically identical to the SSE2 kernel on non-x86 targets.
#[cfg(not(target_arch = "x86_64"))]
fn best_isa() -> Isa {
    Isa::Sse2
}

pub fn run_stress(
    duration: Duration,
    steady_window: Duration,
    isa: &str,
) -> Result<StressResult, StressError> {
    run_stress_with_stop(
        duration,
        steady_window,
        isa,
        Arc::new(AtomicBool::new(false)),
    )
}

pub fn run_stress_with_stop(
    duration: Duration,
    steady_window: Duration,
    isa: &str,
    stop: Arc<AtomicBool>,
) -> Result<StressResult, StressError> {
    let isa = Isa::parse(isa)?;
    if steady_window > duration {
        return Err(StressError::InvalidWindow);
    }
    validate_isa(isa)?;

    let started = Instant::now();
    let steady_start = duration - steady_window;
    let thread_count = thread::available_parallelism()
        .map(NonZeroUsize::get)
        .unwrap_or(1);

    let (iterations, steady_iterations) = thread::scope(|scope| -> Result<(u64, u64), StressError> {
        let mut handles = Vec::with_capacity(thread_count);
        for worker_index in 0..thread_count {
            let stop_flag = Arc::clone(&stop);
            handles.push(scope.spawn(move || {
                run_worker_loop(isa, started, duration, steady_start, worker_index as u64, &stop_flag)
            }));
        }

        let mut total_iterations = 0_u64;
        let mut total_steady = 0_u64;
        for handle in handles {
            let (worker_iterations, worker_steady) = handle
                .join()
                .expect("stress worker thread must not panic")?;
            total_iterations = total_iterations.saturating_add(worker_iterations);
            total_steady = total_steady.saturating_add(worker_steady);
        }
        Ok((total_iterations, total_steady))
    })?;

    let elapsed = started.elapsed();
    Ok(StressResult {
        isa,
        elapsed,
        iterations,
        steady_iterations,
    })
}

fn run_worker_loop(
    isa: Isa,
    started: Instant,
    duration: Duration,
    steady_start: Duration,
    worker_seed: u64,
    stop: &AtomicBool,
) -> Result<(u64, u64), StressError> {
    let mut iterations = 0_u64;
    let mut steady_iterations = 0_u64;
    let mut checksum = 0_f64;

    while !stop.load(Ordering::Relaxed) {
        let elapsed = started.elapsed();
        if elapsed >= duration {
            break;
        }
        let seed = ((iterations.wrapping_add(worker_seed)) % SEED_MODULUS) as f64;
        checksum += black_box(stress_batch(isa, seed)?);
        iterations += 1;
        if elapsed >= steady_start {
            steady_iterations += 1;
        }
    }

    black_box(checksum);
    Ok((iterations, steady_iterations))
}

#[cfg(target_arch = "x86_64")]
fn validate_isa(isa: Isa) -> Result<(), StressError> {
    let available = match isa {
        Isa::Avx2Fma => {
            std::arch::is_x86_feature_detected!("avx2")
                && std::arch::is_x86_feature_detected!("fma")
        }
        Isa::Avx => std::arch::is_x86_feature_detected!("avx"),
        Isa::Sse2 => true,
    };
    if available {
        Ok(())
    } else {
        Err(StressError::UnsupportedIsa(isa.as_str().to_owned()))
    }
}

#[cfg(not(target_arch = "x86_64"))]
fn validate_isa(isa: Isa) -> Result<(), StressError> {
    if isa == Isa::Sse2 {
        Ok(())
    } else {
        Err(StressError::UnsupportedPlatform(std::env::consts::ARCH))
    }
}

#[cfg(target_arch = "x86_64")]
fn stress_batch(isa: Isa, seed: f64) -> Result<f64, StressError> {
    let checksum = match isa {
        Isa::Avx2Fma => unsafe { batch_avx2_fma(seed) },
        Isa::Avx => unsafe { batch_avx(seed) },
        Isa::Sse2 => unsafe { batch_sse2(seed) },
    };
    Ok(checksum)
}

#[cfg(not(target_arch = "x86_64"))]
fn stress_batch(isa: Isa, seed: f64) -> Result<f64, StressError> {
    if isa != Isa::Sse2 {
        return Err(StressError::UnsupportedPlatform(std::env::consts::ARCH));
    }
    Ok(batch_scalar(seed))
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2,fma")]
unsafe fn batch_avx2_fma(seed: f64) -> f64 {
    let multiplier = _mm256_set1_pd(MULTIPLIER);
    let addend = _mm256_set1_pd(ADDEND);
    let mut accumulator = _mm256_set_pd(seed + 3.0, seed + 2.0, seed + 1.0, seed);
    for _ in 0..BATCH_ROUNDS {
        accumulator = _mm256_fmadd_pd(accumulator, multiplier, addend);
    }
    let mut lanes = [0.0_f64; 4];
    unsafe { _mm256_storeu_pd(lanes.as_mut_ptr(), accumulator) };
    lanes.iter().sum()
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx")]
unsafe fn batch_avx(seed: f64) -> f64 {
    let multiplier = _mm256_set1_pd(MULTIPLIER);
    let addend = _mm256_set1_pd(ADDEND);
    let mut accumulator = _mm256_set_pd(seed + 3.0, seed + 2.0, seed + 1.0, seed);
    for _ in 0..BATCH_ROUNDS {
        let product = _mm256_mul_pd(accumulator, multiplier);
        accumulator = _mm256_add_pd(product, addend);
    }
    let mut lanes = [0.0_f64; 4];
    unsafe { _mm256_storeu_pd(lanes.as_mut_ptr(), accumulator) };
    lanes.iter().sum()
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "sse2")]
unsafe fn batch_sse2(seed: f64) -> f64 {
    let multiplier = _mm_set1_pd(MULTIPLIER);
    let addend = _mm_set1_pd(ADDEND);
    let mut accumulator = _mm_set_pd(seed + 1.0, seed);
    for _ in 0..BATCH_ROUNDS {
        let product = _mm_mul_pd(accumulator, multiplier);
        accumulator = _mm_add_pd(product, addend);
    }
    let mut lanes = [0.0_f64; 2];
    unsafe { _mm_storeu_pd(lanes.as_mut_ptr(), accumulator) };
    lanes.iter().sum()
}

#[cfg(not(target_arch = "x86_64"))]
fn batch_scalar(seed: f64) -> f64 {
    let mut lanes = [seed, seed + 1.0];
    for _ in 0..BATCH_ROUNDS {
        lanes[0] = lanes[0] * MULTIPLIER + ADDEND;
        lanes[1] = lanes[1] * MULTIPLIER + ADDEND;
    }
    lanes.iter().sum()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn detect_isa_returns_supported_tier() {
        assert!(matches!(detect_isa(), "AVX2_FMA" | "AVX" | "SSE2"));
    }

    #[test]
    fn short_stress_run_produces_iterations() {
        let result = run_stress(
            Duration::from_millis(50),
            Duration::from_millis(10),
            detect_isa(),
        )
        .expect("short stress run must succeed");
        assert!(result.iterations > 0);
        assert_eq!(result.isa.as_str(), detect_isa());
        assert!(result.steady_iterations <= result.iterations);
    }

    #[test]
    fn stop_flag_ends_run_immediately() {
        let stop = Arc::new(AtomicBool::new(true));
        let result = run_stress_with_stop(Duration::from_secs(10), Duration::ZERO, "SSE2", stop)
            .expect("stopped stress run must succeed");
        assert_eq!(result.iterations, 0);
    }

    #[test]
    fn steady_window_longer_than_duration_is_rejected() {
        let error = run_stress(Duration::from_secs(1), Duration::from_secs(2), "SSE2")
            .expect_err("invalid window must fail");
        assert!(matches!(error, StressError::InvalidWindow));
    }
}
