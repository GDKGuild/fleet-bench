use serde_json::json;
use std::fs;
use std::path::{Path, PathBuf};

const DMI_DIR: &str = "sys/class/dmi/id";
const JUNK_SERIALS: [&str; 6] = [
    "To Be Filled By O.E.M.",
    "Default string",
    "System Serial Number",
    "00000000",
    "None",
    "N/A",
];
const KB_PER_GIB: f64 = 1_048_576.0;

#[derive(Debug, Clone, Default, PartialEq)]
pub struct SmbiosInfo {
    pub manufacturer: Option<String>,
    pub model: Option<String>,
    pub cpu_model: Option<String>,
    pub ram_total_gb: Option<f64>,
    pub bios_version: Option<String>,
    pub motherboard: Option<String>,
    pub serial_number: Option<String>,
    pub board_serial: Option<String>,
    pub product_uuid: Option<String>,
    pub mac_address: Option<String>,
    pub hostname: Option<String>,
    pub ram_slots_json: Option<String>,
    pub storage_json: Option<String>,
    pub nics_json: Option<String>,
    pub os_license_info: Option<String>,
}

pub fn collect(root: &Path) -> SmbiosInfo {
    let dmi_dir = root.join(DMI_DIR);
    SmbiosInfo {
        manufacturer: read_field(&dmi_dir.join("sys_vendor")),
        model: read_field(&dmi_dir.join("product_name")),
        cpu_model: read_cpu_model(&root.join("proc/cpuinfo")),
        ram_total_gb: read_mem_total(&root.join("proc/meminfo")),
        bios_version: read_field(&dmi_dir.join("bios_version")),
        motherboard: read_field(&dmi_dir.join("board_name")),
        serial_number: read_serial(&dmi_dir.join("product_serial")),
        board_serial: read_serial(&dmi_dir.join("board_serial")),
        product_uuid: read_serial(&dmi_dir.join("product_uuid")),
        mac_address: read_primary_mac(&root.join("sys/class/net")),
        hostname: read_field(&root.join("proc/sys/kernel/hostname")),
        ram_slots_json: None,
        storage_json: read_storage_json(&root.join("sys/block")),
        nics_json: read_nics_json(&root.join("sys/class/net")),
        os_license_info: read_os_info(root),
    }
}

pub fn sanitize_serial(value: Option<String>) -> Option<String> {
    let value = value?;
    let trimmed = value.trim();
    if trimmed.is_empty()
        || trimmed.chars().all(|character| character == '0')
        || JUNK_SERIALS
            .iter()
            .any(|junk| trimmed.eq_ignore_ascii_case(junk))
    {
        return None;
    }
    Some(trimmed.to_owned())
}

fn read_serial(path: &Path) -> Option<String> {
    sanitize_serial(read_field(path))
}

fn read_field(path: &Path) -> Option<String> {
    read_file(path).and_then(|contents| {
        let trimmed = contents.trim();
        if trimmed.is_empty() {
            None
        } else {
            Some(trimmed.to_owned())
        }
    })
}

fn read_file(path: &Path) -> Option<String> {
    match fs::read_to_string(path) {
        Ok(contents) => Some(contents),
        Err(error) => {
            eprintln!("warning: cannot read {}: {error}", path.display());
            None
        }
    }
}

fn read_cpu_model(path: &Path) -> Option<String> {
    let contents = read_file(path)?;
    contents.lines().find_map(|line| {
        let (key, value) = line.split_once(':')?;
        if key.trim() != "model name" {
            return None;
        }
        let model = value.trim();
        (!model.is_empty()).then(|| model.to_owned())
    })
}

fn read_mem_total(path: &Path) -> Option<f64> {
    let contents = read_file(path)?;
    let raw = contents
        .lines()
        .find_map(|line| line.strip_prefix("MemTotal:"))?
        .trim();
    let text = raw.split_whitespace().next().unwrap_or("");
    let kb = match text.parse::<u64>() {
        Ok(value) => value,
        Err(error) => {
            eprintln!("warning: cannot parse MemTotal value {text:?}: {error}");
            return None;
        }
    };
    Some(((kb as f64 / KB_PER_GIB) * 10.0).round() / 10.0)
}

fn read_primary_mac(directory: &Path) -> Option<String> {
    let entries = match fs::read_dir(directory) {
        Ok(entries) => entries,
        Err(error) => {
            eprintln!("warning: cannot list {}: {error}", directory.display());
            return None;
        }
    };

    let mut names = Vec::new();
    for entry in entries {
        match entry {
            Ok(entry) => names.push(entry.file_name()),
            Err(error) => eprintln!(
                "warning: cannot read a NIC entry under {}: {error}",
                directory.display()
            ),
        }
    }
    names.sort();

    for name in names {
        let interface: PathBuf = directory.join(&name);
        if name == "lo" || !interface.join("device").exists() {
            continue;
        }
        if let Some(address) =
            read_field(&interface.join("address")).filter(|mac| is_valid_mac(mac))
        {
            return Some(address.to_lowercase());
        }
    }
    None
}

fn read_storage_json(directory: &Path) -> Option<String> {
    let entries = match fs::read_dir(directory) {
        Ok(entries) => entries,
        Err(error) => {
            eprintln!("warning: cannot list {}: {error}", directory.display());
            return None;
        }
    };

    let mut names = Vec::new();
    for entry in entries {
        match entry {
            Ok(entry) => names.push(entry.file_name()),
            Err(error) => eprintln!(
                "warning: cannot read a block device under {}: {error}",
                directory.display()
            ),
        }
    }
    names.sort();

    let mut drives = Vec::new();
    for name in names {
        let name_str = name.to_string_lossy();
        if name_str.starts_with("loop")
            || name_str.starts_with("ram")
            || name_str.starts_with("dm-")
        {
            continue;
        }
        let dev_dir = directory.join(&name);
        let sectors = read_field(&dev_dir.join("size"))
            .and_then(|value| value.parse::<u64>().ok())
            .unwrap_or(0);
        let size_gb = if sectors > 0 {
            Some(((sectors as f64 * 512.0 / 1_000_000_000.0) * 10.0).round() / 10.0)
        } else {
            None
        };
        let model = read_field(&dev_dir.join("device/model"));
        drives.push(json!({
            "name": name_str,
            "model": model,
            "size_gb": size_gb,
        }));
    }

    (!drives.is_empty()).then(|| json!(drives).to_string())
}

fn read_nics_json(directory: &Path) -> Option<String> {
    let entries = match fs::read_dir(directory) {
        Ok(entries) => entries,
        Err(error) => {
            eprintln!("warning: cannot list {}: {error}", directory.display());
            return None;
        }
    };

    let mut names = Vec::new();
    for entry in entries {
        match entry {
            Ok(entry) => names.push(entry.file_name()),
            Err(error) => eprintln!(
                "warning: cannot read a NIC entry under {}: {error}",
                directory.display()
            ),
        }
    }
    names.sort();

    let mut nics = Vec::new();
    for name in names {
        let interface = directory.join(&name);
        if name == "lo" || !interface.join("device").exists() {
            continue;
        }
        let mac = read_field(&interface.join("address")).map(|value| value.to_lowercase());
        let state = read_field(&interface.join("operstate"));
        nics.push(json!({
            "name": name.to_string_lossy(),
            "mac": mac,
            "state": state,
        }));
    }

    (!nics.is_empty()).then(|| json!(nics).to_string())
}

fn read_os_info(root: &Path) -> Option<String> {
    let distro = read_file(&root.join("etc/os-release")).and_then(|contents| {
        contents.lines().find_map(|line| {
            let value = line.strip_prefix("PRETTY_NAME=")?;
            let trimmed = value.trim().trim_matches('"');
            (!trimmed.is_empty()).then(|| trimmed.to_owned())
        })
    });
    let kernel = read_field(&root.join("proc/sys/kernel/osrelease"));
    match (distro, kernel) {
        (Some(distro), Some(kernel)) => Some(format!("{distro} (Linux {kernel})")),
        (Some(distro), None) => Some(distro),
        (None, Some(kernel)) => Some(format!("Linux {kernel}")),
        (None, None) => None,
    }
}

fn is_valid_mac(value: &str) -> bool {
    let segments: Vec<&str> = value.split(':').collect();
    segments.len() == 6
        && segments
            .iter()
            .all(|part| part.len() == 2 && part.bytes().all(|byte| byte.is_ascii_hexdigit()))
        && !segments.iter().all(|part| *part == "00")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn junk_serials_become_none() {
        for junk in JUNK_SERIALS {
            assert_eq!(sanitize_serial(Some(junk.to_owned())), None);
        }
        assert_eq!(
            sanitize_serial(Some(" To Be Filled By O.E.M. ".to_owned())),
            None
        );
        assert_eq!(sanitize_serial(Some("000000000000".to_owned())), None);
        assert_eq!(sanitize_serial(None), None);
        assert_eq!(
            sanitize_serial(Some(" SGH349PJGF ".to_owned())).as_deref(),
            Some("SGH349PJGF")
        );
    }
}
