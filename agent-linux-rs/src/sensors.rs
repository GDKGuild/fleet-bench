use std::collections::BTreeMap;
use std::fs;
use std::io::ErrorKind;
use std::path::{Path, PathBuf};
use std::time::Instant;

const CPU_HWMON: [&str; 4] = ["coretemp", "k10temp", "zenpower", "cpu_thermal"];

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SensorSnapshot {
    pub temp_c: Option<f64>,
    pub tj_max_c: Option<f64>,
    pub power_w: Option<f64>,
}

struct RaplDomain {
    energy_path: PathBuf,
    max_path: PathBuf,
}

pub struct SensorReader {
    temp_inputs: Vec<PathBuf>,
    tjmax_inputs: Vec<PathBuf>,
    rapl_domains: Vec<RaplDomain>,
    previous_energy: BTreeMap<PathBuf, (Instant, u64)>,
}

impl SensorReader {
    pub fn new(root: &Path) -> Self {
        let mut temp_inputs = Vec::new();
        let mut tjmax_inputs = Vec::new();

        for hwmon in sorted_entries(&root.join("sys/class/hwmon")) {
            let name = hwmon
                .file_name()
                .and_then(|value| value.to_str())
                .unwrap_or("");
            if !name.starts_with("hwmon") {
                continue;
            }
            let sensor = read_optional_field(&hwmon.join("name"))
                .unwrap_or_default()
                .to_lowercase();
            let is_cpu = CPU_HWMON.iter().any(|candidate| sensor.contains(candidate));

            for path in sorted_entries(&hwmon) {
                let file = path
                    .file_name()
                    .and_then(|value| value.to_str())
                    .unwrap_or("");
                let Some(index) = file
                    .strip_prefix("temp")
                    .and_then(|suffix| suffix.strip_suffix("_input"))
                else {
                    continue;
                };
                let index = index.to_owned();
                let label = read_optional_field(&hwmon.join(format!("temp{index}_label")))
                    .unwrap_or_default()
                    .to_lowercase();
                if is_cpu || label.contains("package") || label.contains("cpu") {
                    temp_inputs.push(path);
                }
                if sensor.contains("coretemp") {
                    let max_path = hwmon.join(format!("temp{index}_max"));
                    if max_path.exists() {
                        tjmax_inputs.push(max_path);
                    }
                }
            }
        }

        let mut rapl_domains = Vec::new();
        for path in sorted_entries(&root.join("sys/class/powercap")) {
            let name = path
                .file_name()
                .and_then(|value| value.to_str())
                .unwrap_or("");
            if !is_package_domain(name) {
                continue;
            }
            let energy_path = path.join("energy_uj");
            let max_path = path.join("max_energy_range_uj");
            if energy_path.exists() && max_path.exists() {
                rapl_domains.push(RaplDomain {
                    energy_path,
                    max_path,
                });
            }
        }

        Self {
            temp_inputs,
            tjmax_inputs,
            rapl_domains,
            previous_energy: BTreeMap::new(),
        }
    }

    pub fn power_available(&self) -> bool {
        !self.rapl_domains.is_empty()
    }

    pub fn sample(&mut self) -> SensorSnapshot {
        let temp_c = self
            .temp_inputs
            .iter()
            .filter_map(|path| read_milli_c(path))
            .max()
            .map(|milli_c| milli_c as f64 / 1000.0);
        let tj_max_c = self
            .tjmax_inputs
            .iter()
            .filter_map(|path| read_milli_c(path))
            .max()
            .map(|milli_c| milli_c as f64 / 1000.0);

        let now = Instant::now();
        let mut power_total = 0.0;
        let mut has_power = false;
        for domain in &self.rapl_domains {
            let (Some(energy), Some(max_energy)) =
                (read_u64(&domain.energy_path), read_u64(&domain.max_path))
            else {
                continue;
            };
            if let Some((previous_time, previous_energy)) =
                self.previous_energy.get(&domain.energy_path)
            {
                let elapsed = now.duration_since(*previous_time).as_secs_f64();
                if let Some(power) = rapl_power_w(energy, *previous_energy, max_energy, elapsed) {
                    power_total += power;
                    has_power = true;
                }
            }
            self.previous_energy
                .insert(domain.energy_path.clone(), (now, energy));
        }

        SensorSnapshot {
            temp_c,
            tj_max_c,
            power_w: has_power.then_some(power_total),
        }
    }
}

pub fn rapl_power_w(current_uj: u64, previous_uj: u64, max_uj: u64, dt_sec: f64) -> Option<f64> {
    if max_uj == 0 || !dt_sec.is_finite() || dt_sec <= 0.0 {
        return None;
    }
    let delta =
        (current_uj as u128 + max_uj as u128).saturating_sub(previous_uj as u128) % max_uj as u128;
    Some(delta as f64 / (dt_sec * 1_000_000.0))
}

fn is_package_domain(name: &str) -> bool {
    name == "intel-rapl"
        || name
            .strip_prefix("intel-rapl:")
            .is_some_and(|suffix| !suffix.is_empty() && !suffix.contains(':'))
}

fn sorted_entries(directory: &Path) -> Vec<PathBuf> {
    let entries = match fs::read_dir(directory) {
        Ok(entries) => entries,
        Err(error) => {
            eprintln!("warning: cannot list {}: {error}", directory.display());
            return Vec::new();
        }
    };

    let mut paths = Vec::new();
    for entry in entries {
        match entry {
            Ok(entry) => paths.push(entry.path()),
            Err(error) => eprintln!(
                "warning: cannot read an entry under {}: {error}",
                directory.display()
            ),
        }
    }
    paths.sort();
    paths
}

fn read_optional_field(path: &Path) -> Option<String> {
    match fs::read_to_string(path) {
        Ok(contents) => Some(contents.trim().to_owned()),
        Err(error) if error.kind() == ErrorKind::NotFound => None,
        Err(error) => {
            eprintln!("warning: cannot read {}: {error}", path.display());
            None
        }
    }
}

fn read_milli_c(path: &Path) -> Option<i64> {
    read_number(path)
}

fn read_u64(path: &Path) -> Option<u64> {
    read_number(path)
}

fn read_number<T>(path: &Path) -> Option<T>
where
    T: std::str::FromStr,
    T::Err: std::fmt::Debug,
{
    let contents = read_optional_field(path)?;
    match contents.parse::<T>() {
        Ok(value) => Some(value),
        Err(error) => {
            eprintln!(
                "warning: cannot parse number in {}: {error:?}",
                path.display()
            );
            None
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rapl_power_handles_counter_wrap() {
        assert_eq!(
            rapl_power_w(1_000_000, 999_000_000, 1_000_000_000, 1.0),
            Some(2.0)
        );
    }

    #[test]
    fn rapl_power_handles_normal_delta_and_invalid_inputs() {
        assert_eq!(
            rapl_power_w(1_500_000, 1_000_000, 1_000_000_000, 0.5),
            Some(1.0)
        );
        assert_eq!(rapl_power_w(10, 5, 0, 1.0), None);
        assert_eq!(rapl_power_w(10, 5, 100, 0.0), None);
    }
}
