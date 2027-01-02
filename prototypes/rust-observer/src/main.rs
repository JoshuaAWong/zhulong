#![windows_subsystem = "windows"]

mod codex;
mod fast;
mod ink;
mod listen;
mod notice;
mod sample;
mod sources;
mod window;
use std::io;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    match std::env::args().nth(1).as_deref() {
        None => {
            // 双击只作短时预览，不加载本地设置或接入任何事件源。
            let mut demo = notice::Config::parse(include_str!("../observer.example.json"))?;
            demo.lanes = 4;
            demo.duration_ms = 5000;
            listen::run(demo, true)?;
        }
        Some(mode @ ("bench" | "bench-fast")) => {
            let mut sampler = sample::Sampler::new(mode == "bench-fast");
            println!("ready");
            for line in io::stdin().lines() {
                if line? != "sample" {
                    break;
                }
                println!("{}", serde_json::to_string(&sampler.read())?);
            }
        }
        Some(mode @ ("sample" | "sample-fast")) => {
            let mut sampler = sample::Sampler::new(mode == "sample-fast");
            sampler.read();
            std::thread::sleep(std::time::Duration::from_secs(1));
            println!("{}", serde_json::to_string_pretty(&sampler.read())?);
        }
        Some("stop") => listen::stop()?,
        Some(command @ ("listen" | "preview")) => {
            let text = match std::env::args().nth(2) {
                Some(file) => std::fs::read_to_string(file)?,
                None if command == "preview" => {
                    include_str!("../observer.example.json").to_string()
                }
                None => std::fs::read_to_string(
                    std::env::current_exe()?.with_file_name("observer.json"),
                )?,
            };
            listen::run(notice::Config::parse(&text)?, command == "preview")?;
        }
        _ => {
            return Err(
                "用法：zhulong-observer sample | sample-fast | bench | bench-fast | preview [配置] | listen [配置] | stop"
                    .into(),
            );
        }
    }
    Ok(())
}
