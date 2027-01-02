use serde::Serialize;
use std::collections::BTreeMap;
use std::ptr::null_mut;
use std::time::{SystemTime, UNIX_EPOCH};
use windows_sys::Wdk::System::SystemInformation::{
    NtQuerySystemInformation, SystemProcessorPerformanceInformation,
};
use windows_sys::Win32::{
    Foundation::{CloseHandle, INVALID_HANDLE_VALUE},
    Storage::FileSystem::{CreateFileW, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING},
    System::{
        IO::DeviceIoControl,
        Ioctl::{DISK_PERFORMANCE, IOCTL_DISK_PERFORMANCE},
        ProcessStatus::{GetPerformanceInfo, PERFORMANCE_INFORMATION},
        SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX},
        Threading::GetActiveProcessorCount,
        WindowsProgramming::SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION as Core,
    },
};

#[derive(Serialize)]
pub struct Sample {
    pub timestamp: u128,
    cpu: Option<f64>,
    peak: Option<f64>,
    commit: Option<usize>,
    limit: Option<usize>,
    physical: Option<u64>,
    total: Option<u64>,
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    disks: BTreeMap<u32, Option<[i64; 2]>>,
    #[serde(flatten)]
    fast: Option<crate::fast::Metrics>,
}

pub struct Sampler {
    previous: Vec<Core>,
    drives: Vec<u32>,
    fast: Option<crate::fast::Tracker>,
}

impl Sampler {
    pub fn new(fast: bool) -> Self {
        Self {
            previous: vec![],
            drives: if fast {
                vec![]
            } else {
                (0..32).filter(|n| disk(*n).is_some()).collect()
            },
            fast: fast.then(crate::fast::Tracker::default),
        }
    }

    pub fn read(&mut self) -> Sample {
        let timestamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis();
        let current = cores();
        let load = cpu_load(&self.previous, &current);
        self.previous = current;
        let mut mem = MEMORYSTATUSEX {
            dwLength: size_of::<MEMORYSTATUSEX>() as u32,
            ..Default::default()
        };
        let mut perf = PERFORMANCE_INFORMATION::default();
        let physical_ok = unsafe { GlobalMemoryStatusEx(&mut mem) } != 0;
        let commit_ok =
            unsafe { GetPerformanceInfo(&mut perf, size_of::<PERFORMANCE_INFORMATION>() as u32) }
                != 0;
        Sample {
            timestamp,
            cpu: load.map(|x| x.0),
            peak: load.map(|x| x.1),
            commit: commit_ok.then(|| perf.CommitTotal * perf.PageSize),
            limit: commit_ok.then(|| perf.CommitLimit * perf.PageSize),
            physical: physical_ok.then(|| mem.ullTotalPhys - mem.ullAvailPhys),
            total: physical_ok.then_some(mem.ullTotalPhys),
            disks: self.drives.iter().map(|&n| (n, disk(n))).collect(),
            fast: self
                .fast
                .as_mut()
                .map(|tracker| tracker.read(self.previous.len(), perf.PageSize)),
        }
    }
}

fn cores() -> Vec<Core> {
    let count = unsafe { GetActiveProcessorCount(u16::MAX) }.clamp(1, 1024);
    let mut values = vec![Core::default(); count as usize];
    let size = count * size_of::<Core>() as u32;
    let mut filled = 0;
    let status = unsafe {
        NtQuerySystemInformation(
            SystemProcessorPerformanceInformation,
            values.as_mut_ptr().cast(),
            size,
            &mut filled,
        )
    };
    if status < 0 || filled != size {
        return vec![];
    }
    values
}

fn cpu_load(old: &[Core], new: &[Core]) -> Option<(f64, f64)> {
    if old.is_empty() || old.len() != new.len() {
        return None;
    }
    let (mut busy, mut total, mut peak) = (0., 0., 0_f64);
    for (a, b) in old.iter().zip(new) {
        let dt = (b.KernelTime - a.KernelTime) + (b.UserTime - a.UserTime);
        let idle = b.IdleTime - a.IdleTime;
        if dt <= 0 || idle < 0 {
            return None;
        }
        let active = (dt - idle).max(0) as f64;
        peak = peak.max(active * 100. / dt as f64);
        total += dt as f64;
        busy += active;
    }
    Some((busy * 100. / total, peak))
}

// 零访问权限打开物理盘，只发读性能计数器请求，逐次释放句柄。
fn disk(number: u32) -> Option<[i64; 2]> {
    let name: Vec<_> = format!(r"\\.\PhysicalDrive{number}")
        .encode_utf16()
        .chain([0])
        .collect();
    let handle = unsafe {
        CreateFileW(
            name.as_ptr(),
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            null_mut(),
            OPEN_EXISTING,
            0,
            null_mut(),
        )
    };
    if handle == INVALID_HANDLE_VALUE {
        return None;
    }
    let mut perf = DISK_PERFORMANCE::default();
    let size = size_of::<DISK_PERFORMANCE>() as u32;
    let mut filled = 0;
    let ok = unsafe {
        let ok = DeviceIoControl(
            handle,
            IOCTL_DISK_PERFORMANCE,
            null_mut(),
            0,
            (&raw mut perf).cast(),
            size,
            &mut filled,
            null_mut(),
        );
        CloseHandle(handle);
        ok != 0 && filled == size
    };
    ok.then_some([perf.BytesRead, perf.BytesWritten])
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn weighted_load_warmup_and_reset() {
        let a = Core::default();
        let b = Core {
            KernelTime: 75,
            UserTime: 25,
            IdleTime: 50,
            ..a
        };
        let c = Core {
            KernelTime: 30,
            UserTime: 20,
            IdleTime: 10,
            ..a
        };
        assert_eq!(cpu_load(&[], &[b]), None);
        assert_eq!(cpu_load(&[a], &[b, c]), None);
        assert_eq!(cpu_load(&[b], &[a]), None);
        assert_eq!(cpu_load(&[b], &[b]), None);
        assert_eq!(cpu_load(&[a, a], &[b, c]), Some((60., 80.)));
    }
}
