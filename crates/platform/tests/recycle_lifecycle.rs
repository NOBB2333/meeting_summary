#![cfg(windows)]

#[test]
#[ignore = "moves a temporary test folder to the Windows Recycle Bin"]
fn recycle_a_temporary_meeting_folder() {
    let name = format!("OpenCap-recycle-test-{}", opencap_core::new_stable_id());
    let path = std::env::temp_dir().join(&name);
    std::fs::create_dir(&path).unwrap();
    std::fs::write(path.join("synthetic.txt"), b"temporary test meeting").unwrap();
    opencap_platform::recycle_path(&path).unwrap();
    assert!(!path.exists());
    println!("recycled temporary test folder: {name}");
}
