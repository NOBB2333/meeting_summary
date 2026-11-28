use anyhow::{Context as _, Result};
use std::path::Path;

/// Ask the OS to recycle an item. Never fall back to permanent deletion.
#[cfg(any(target_os = "macos", target_os = "linux"))]
pub fn recycle_path(path: &Path) -> Result<()> {
    trash::delete(path).context("无法移入系统回收站；文件保留原位置")
}

/// Use the Windows shell's recycle operation on a fresh STA worker thread.
#[cfg(windows)]
pub fn recycle_path(path: &Path) -> Result<()> {
    use std::{os::windows::ffi::OsStrExt, path::Prefix};
    use windows::{
        Win32::{
            Storage::FileSystem::GetDriveTypeW,
            System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize},
            UI::Shell::{
                BHID_Transfer, FOLDERID_RecycleBinFolder, IShellItem, ITransferSource,
                KF_FLAG_DEFAULT, SHCreateItemFromParsingName, SHGetKnownFolderItem,
            },
        },
        core::PCWSTR,
    };

    let drive = match path.components().next() {
        Some(std::path::Component::Prefix(prefix)) => match prefix.kind() {
            Prefix::Disk(letter) | Prefix::VerbatimDisk(letter) => letter,
            _ => anyhow::bail!("网络位置不能保证移入回收站；文件保留原位置"),
        },
        _ => anyhow::bail!("会议目录不是绝对路径；未删除文件"),
    };
    let root: Vec<u16> = format!("{}:\\", drive as char)
        .encode_utf16()
        .chain(Some(0))
        .collect();
    // Windows reports 3 for fixed local volumes. Network and removable drives
    // may bypass the Recycle Bin, so fail before submitting the shell operation.
    anyhow::ensure!(
        unsafe { GetDriveTypeW(PCWSTR(root.as_ptr())) } == 3,
        "该位置不能保证移入回收站；文件保留原位置"
    );
    let mut wide: Vec<u16> = path.as_os_str().encode_wide().collect();
    if wide.starts_with(&[b'\\' as u16, b'\\' as u16, b'?' as u16, b'\\' as u16]) {
        wide.drain(..4);
    }
    anyhow::ensure!(!wide.contains(&0), "会议目录路径无效");
    wide.push(0);
    struct Apartment;
    impl Drop for Apartment {
        fn drop(&mut self) {
            unsafe { CoUninitialize() };
        }
    }
    unsafe {
        CoInitializeEx(None, COINIT_APARTMENTTHREADED)
            .ok()
            .context("无法初始化 Windows 回收站")?;
        let _apartment = Apartment;
        let item: IShellItem =
            SHCreateItemFromParsingName(PCWSTR(wide.as_ptr()), None).context("无法读取会议目录")?;
        let parent = item.GetParent().context("无法读取会议所在目录")?;
        let transfer: ITransferSource = parent
            .BindToHandler(None, &BHID_Transfer)
            .context("该位置不支持安全回收")?;
        let recycle_bin: IShellItem =
            SHGetKnownFolderItem(&FOLDERID_RecycleBinFolder, KF_FLAG_DEFAULT, None)
                .context("无法打开 Windows 回收站")?;
        // RecycleItem is a dedicated operation, unlike DeleteItem with
        // recycle-if-possible flags: it has no permanent-delete fallback.
        let _recycled = transfer
            .RecycleItem(&item, &recycle_bin, 0)
            .context("无法移入 Windows 回收站；文件保留原位置")?;
    }
    Ok(())
}
