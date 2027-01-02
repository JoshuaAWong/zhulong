//! 仅用于实验。独立进程读第一张 NVIDIA 卡，不链接到弹幕或正式版。
use std::{ffi::c_void, io, ptr::null_mut, time::Instant};
use windows_sys::{
    Win32::{Foundation::*, System::LibraryLoader::*},
    core::w,
};

#[repr(C)]
#[derive(Default)]
struct Memory {
    version: u32,
    total: u64,
    reserved: u64,
    free: u64,
    used: u64,
}

#[repr(C)]
struct Temperature {
    version: u32,
    sensor: u32,
    degrees: i32,
}

type Device = *mut c_void;
type Life = unsafe extern "C" fn() -> i32;
type First = unsafe extern "C" fn(u32, *mut Device) -> i32;
type Read<T> = unsafe extern "C" fn(Device, *mut T) -> i32;

fn main() -> io::Result<()> {
    let dll = unsafe { LoadLibraryExW(w!("nvml.dll"), null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32) };
    if dll.is_null() {
        return Err(io::Error::last_os_error());
    }
    let result = collect(dll);
    unsafe {
        FreeLibrary(dll);
    }
    result
}

fn collect(dll: HMODULE) -> io::Result<()> {
    macro_rules! entry {
        ($name:literal, $ty:ty) => {{
            // 签名与 NVIDIA 公开 nvml.h 对齐。任一入口缺失就结束独立实验。
            let address = unsafe { GetProcAddress(dll, concat!($name, "\0").as_ptr()) }
                .ok_or_else(|| io::Error::other(concat!("缺少 ", $name)))?;
            unsafe { std::mem::transmute::<unsafe extern "system" fn() -> isize, $ty>(address) }
        }};
    }
    let init = entry!("nvmlInit_v2", Life);
    let shutdown = entry!("nvmlShutdown", Life);
    let first = entry!("nvmlDeviceGetHandleByIndex_v2", First);
    let temperature = entry!("nvmlDeviceGetTemperatureV", Read<Temperature>);
    let utilization = entry!("nvmlDeviceGetUtilizationRates", Read<[u32; 2]>);
    let memory = entry!("nvmlDeviceGetMemoryInfo_v2", Read<Memory>);
    if unsafe { init() } != 0 {
        return Err(io::Error::other("NVML 未就绪"));
    }
    let run = || -> io::Result<()> {
        let mut device = null_mut();
        if unsafe { first(0, &mut device) } != 0 {
            return Err(io::Error::other("首张显卡不可用"));
        }
        println!("ready");
        for line in io::stdin().lines() {
            if line? != "sample" {
                break;
            }
            let start = Instant::now();
            let mut t = Temperature {
                version: size_of::<Temperature>() as u32 | (1 << 24),
                sensor: 0,
                degrees: 0,
            };
            let mut busy = [0; 2];
            let mut m = Memory {
                version: size_of::<Memory>() as u32 | (2 << 24),
                ..Default::default()
            };
            let temp = (unsafe { temperature(device, &mut t) } == 0).then_some(t.degrees);
            let gpu = (unsafe { utilization(device, &mut busy) } == 0).then_some(busy[0]);
            let ok = unsafe { memory(device, &mut m) } == 0;
            let elapsed = start.elapsed().as_micros();
            let mib = |bytes| ok.then_some(bytes as f64 / 1048576.);
            println!(
                "{}",
                serde_json::json!({"temperature":temp, "busy":gpu,
                "used":mib(m.used), "total":mib(m.total), "query_us":elapsed})
            );
        }
        Ok(())
    };
    let result = run();
    unsafe {
        shutdown();
    }
    result
}
