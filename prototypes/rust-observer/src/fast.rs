//! 与 SystemMonitor.Collect 的只读快采对照。只保留前一轮计数和本次前五名。
use crate::sources::handle;
use serde::Serialize;
use std::{collections::HashMap, os::windows::io::AsRawHandle, ptr::null_mut, time::Instant};
use windows_sys::{
    Wdk::System::SystemInformation::NtQuerySystemInformation,
    Win32::{
        Foundation::*,
        NetworkManagement::{IpHelper::*, Ndis::IfOperStatusUp},
        System::{ProcessStatus::*, Threading::*},
    },
};

const MIB: f64 = 1048576.;
type Bytes = [u64; 2];
type Identity = (u32, u64);
type Top = Vec<(u32, u64, f64)>;

#[derive(Default, Serialize)]
pub struct Metrics {
    page_used: Option<u64>,
    page_total: Option<u64>,
    down: Option<f64>,
    up: Option<f64>,
    working_top: Top,
    private_top: Top,
    cpu_top: Top,
    io_top: Top,
}

struct Process {
    ticks: u64,
    io: Option<Bytes>,
    working: usize,
    private: usize,
}

#[derive(Default)]
pub struct Tracker {
    processes: HashMap<Identity, Process>,
    interfaces: HashMap<u64, Bytes>,
    process_time: Option<Instant>,
    network_time: Option<Instant>,
}

fn delta(before: Bytes, after: Bytes) -> Option<Bytes> {
    Some([
        after[0].checked_sub(before[0])?,
        after[1].checked_sub(before[1])?,
    ])
}

fn rank(top: &mut Top, (pid, created): Identity, value: f64) {
    if value > 0. {
        // 保留系统枚举的先后顺序，与快采的稳定排序一致。
        let index = top.partition_point(|x| x.2 >= value);
        if index < 5 {
            top.insert(index, (pid, created, value));
            top.truncate(5);
        }
    }
}

impl Tracker {
    pub fn read(&mut self, cores: usize, page_size: usize) -> Metrics {
        let mut result = Metrics::default();
        if let Some([used, total]) = pagefile(page_size) {
            result.page_used = Some(used);
            result.page_total = Some(total);
        }
        let now = Instant::now();
        let ids = process_ids();
        let mut next = HashMap::with_capacity(ids.len());
        for pid in ids.into_iter().filter(|&pid| pid != 0) {
            let Some((id, row)) = process(pid) else {
                continue;
            };
            let row = next.entry(id).or_insert(row);
            rank(&mut result.working_top, id, row.working as f64 / MIB);
            rank(&mut result.private_top, id, row.private as f64 / MIB);
            let (Some(prev), Some(at)) = (self.processes.get(&id), self.process_time) else {
                continue;
            };
            let seconds = now.duration_since(at).as_secs_f64();
            if seconds == 0. {
                continue;
            }
            if cores > 0
                && let Some(ticks) = row.ticks.checked_sub(prev.ticks)
            {
                rank(
                    &mut result.cpu_top,
                    id,
                    (ticks as f64 / 100000. / seconds / cores as f64).min(100.),
                );
            }
            if let (Some(a), Some(b)) = (prev.io, row.io)
                && let Some([r, w]) = delta(a, b)
            {
                rank(
                    &mut result.io_top,
                    id,
                    r as f64 / MIB / seconds + w as f64 / MIB / seconds,
                );
            }
        }
        self.processes = next;
        self.process_time = Some(now);
        let now = Instant::now();
        let next = interfaces();
        if let Some(previous) = self.network_time {
            let seconds = now.duration_since(previous).as_secs_f64();
            for (id, &value) in &next {
                if seconds > 0.
                    && let Some([r, w]) = self.interfaces.get(id).and_then(|&old| delta(old, value))
                {
                    *result.down.get_or_insert(0.) += r as f64 / MIB / seconds;
                    *result.up.get_or_insert(0.) += w as f64 / MIB / seconds;
                }
            }
        }
        self.interfaces = next;
        self.network_time = Some(now);
        result
    }
}

fn process_ids() -> Vec<u32> {
    let mut ids = vec![0u32; 2048];
    loop {
        let size = size_of_val(&*ids) as u32;
        let mut used = 0;
        if unsafe { K32EnumProcesses(ids.as_mut_ptr(), size, &mut used) } == 0 {
            return vec![];
        }
        if used < size {
            ids.truncate(used as usize / 4);
            return ids;
        }
        // 填满缓冲区时还不能证明枚举完整。
        ids.resize(ids.len() * 2, 0);
    }
}

fn process(pid: u32) -> Option<(Identity, Process)> {
    let ticks = |t: FILETIME| ((t.dwHighDateTime as u64) << 32) | t.dwLowDateTime as u64;
    let mut mem = PROCESS_MEMORY_COUNTERS_EX {
        cb: size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32,
        ..Default::default()
    };
    let mut io = IO_COUNTERS::default();
    let [mut created, mut exit, mut kernel, mut user] = [FILETIME::default(); 4];
    unsafe {
        // 只申请查询权限。创建时间、计时、工作集和 I/O 来自同一句柄。
        let owner = handle(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid)).ok()?;
        let h = owner.as_raw_handle();
        // 内核伪进程返回空值或短名。普通程序的设备路径不解析也不保存。
        let mut image = [0; 1024];
        let len = K32GetProcessImageFileNameW(h, image.as_mut_ptr(), image.len() as u32) as usize;
        if len == 0
            || ["System", "Registry", "MemCompression", "Memory Compression"]
                .iter()
                .any(|s| s.len() == len && image[..len].iter().copied().eq(s.encode_utf16()))
        {
            return None;
        }
        if GetProcessTimes(h, &mut created, &mut exit, &mut kernel, &mut user) == 0
            || K32GetProcessMemoryInfo(h, (&raw mut mem).cast(), mem.cb) == 0
        {
            return None;
        }
        Some((
            (pid, ticks(created)),
            Process {
                ticks: ticks(kernel) + ticks(user),
                io: (GetProcessIoCounters(h, &mut io) != 0)
                    .then_some([io.ReadTransferCount, io.WriteTransferCount]),
                working: mem.WorkingSetSize,
                private: mem.PrivateUsage,
            },
        ))
    }
}

fn interfaces() -> HashMap<u64, Bytes> {
    let mut counters = HashMap::new();
    let mut table = null_mut();
    unsafe {
        if GetIfTable2(&mut table) == NO_ERROR {
            let first = (&raw const (*table).Table).cast::<MIB_IF_ROW2>();
            for row in std::slice::from_raw_parts(first, (*table).NumEntries as usize) {
                if row.OperStatus == IfOperStatusUp && row.Type != IF_TYPE_SOFTWARE_LOOPBACK {
                    counters.insert(row.InterfaceLuid.Value, [row.InOctets, row.OutOctets]);
                }
            }
            FreeMibTable(table.cast());
        }
    }
    counters
}

fn pagefile(page_size: usize) -> Option<Bytes> {
    if page_size == 0 {
        return None;
    }
    // 沿用 NativeCounters.Pagefile 的信息类 18。只取分页计数，不读路径。
    let mut data = vec![0u32; 16384];
    let mut used = 0;
    let size = size_of_val(&*data) as u32;
    if unsafe { NtQuerySystemInformation(18, data.as_mut_ptr().cast(), size, &mut used) } < 0
        || used > size
    {
        return None;
    }
    let mut rows = &data[..used as usize / 4];
    let (mut active, mut total) = (0u64, 0u64);
    while rows.len() >= 4 {
        total += rows[1] as u64;
        active += rows[2] as u64;
        let step = rows[0] as usize;
        if step == 0 {
            return Some([active * page_size as u64, total * page_size as u64]);
        }
        if step < 16 || !step.is_multiple_of(4) {
            return None;
        }
        rows = rows.get(step / 4..)?;
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn counters_and_top_five() {
        assert_eq!(delta([16, 5], [15, 7]), None);
        assert_eq!(delta([16, 5], [22, 4]), None);
        assert_eq!(delta([16, 5], [22, 7]), Some([6, 2]));
        let mut top = vec![];
        for pid in [3, 0, 6, 4, 5, 1, 2] {
            rank(&mut top, (pid, 0), pid as f64);
        }
        assert_eq!(top.iter().map(|v| v.0).collect::<Vec<_>>(), [6, 5, 4, 3, 2]);
        rank(&mut top, (1, 0), 6.);
        assert_eq!(top[0].0, 6);
        assert_eq!(top[1].0, 1);
    }
}
