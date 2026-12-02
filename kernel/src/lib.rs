mod profile;
use profile::{catalog, resolve};

/// # Safety
/// Input spans must be readable and a non-null output must be writable up to capacity.
#[no_mangle]
pub unsafe extern "C" fn hp_plugin_catalog_v1(
    profile: *const u8,
    profile_len: usize,
    platform: *const u8,
    platform_len: usize,
    output: *mut u8,
    capacity: usize,
) -> i32 {
    if profile.is_null() || platform.is_null() || profile_len > 1024 * 1024 || platform_len > 128 {
        return -1;
    }
    let Ok(platform) = std::str::from_utf8(std::slice::from_raw_parts(platform, platform_len))
    else {
        return -1;
    };
    match catalog(std::slice::from_raw_parts(profile, profile_len), platform) {
        Ok(json) => write_output(&json, output, capacity),
        Err(code) => code,
    }
}

unsafe fn write_output(text: &str, output: *mut u8, capacity: usize) -> i32 {
    if !output.is_null() && capacity >= text.len() {
        std::ptr::copy_nonoverlapping(text.as_ptr(), output, text.len());
    }
    text.len() as i32
}

/// # Safety
/// Inputs must denote readable spans of their supplied lengths. A non-null
/// output must denote a writable span of `capacity` bytes.
#[no_mangle]
pub unsafe extern "C" fn hp_resolve_v1(
    profile: *const u8,
    profile_len: usize,
    platform: *const u8,
    platform_len: usize,
    service: *const u8,
    service_len: usize,
    abi: u32,
    output: *mut u8,
    capacity: usize,
) -> i32 {
    if profile.is_null()
        || platform.is_null()
        || service.is_null()
        || profile_len > 1024 * 1024
        || platform_len > 128
        || service_len > 128
    {
        return -1;
    }
    let profile = std::slice::from_raw_parts(profile, profile_len);
    let Ok(platform) = std::str::from_utf8(std::slice::from_raw_parts(platform, platform_len))
    else {
        return -1;
    };
    let Ok(service) = std::str::from_utf8(std::slice::from_raw_parts(service, service_len)) else {
        return -1;
    };
    let entry = match resolve(profile, platform, service, abi) {
        Ok(entry) => entry,
        Err(code) => return code,
    };
    write_output(&entry, output, capacity)
}

#[cfg(target_os = "android")]
mod android {
    use super::{catalog, resolve};
    use jni::{
        objects::{JByteArray, JObject},
        sys::jstring,
        JNIEnv,
    };

    #[no_mangle]
    pub extern "system" fn Java_com_harness_portable_PlatformUi_resolve(
        env: JNIEnv,
        _this: JObject,
        profile: JByteArray,
    ) -> jstring {
        query(env, profile, |bytes| resolve(bytes, "android", "ui", 1))
    }

    #[no_mangle]
    pub extern "system" fn Java_com_harness_portable_PlatformUi_catalog(
        env: JNIEnv,
        _this: JObject,
        profile: JByteArray,
    ) -> jstring {
        query(env, profile, |bytes| catalog(bytes, "android"))
    }

    fn query(
        mut env: JNIEnv,
        profile: JByteArray,
        read: impl FnOnce(&[u8]) -> Result<String, i32>,
    ) -> jstring {
        let result = env
            .convert_byte_array(profile)
            .map_err(|_| -1)
            .and_then(|bytes| read(&bytes))
            .and_then(|entry| env.new_string(entry).map_err(|_| -1));
        match result {
            Ok(entry) => entry.into_raw(),
            Err(code) => {
                let _ = env.throw_new(
                    "java/lang/IllegalStateException",
                    format!("Invalid UI plugin profile ({code})"),
                );
                std::ptr::null_mut()
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    const PROFILE: &[u8] = include_bytes!("../../shared/ui-plugins.json");

    #[test]
    fn catalog_includes_unselected_and_other_platform_providers() {
        let mut manifest: serde_json::Value = serde_json::from_slice(PROFILE).unwrap();
        manifest["plugins"].as_array_mut().unwrap().push(serde_json::json!({
            "id": "custom", "platform": "windows", "service": "ui", "abi": 1, "entry": "Other.dll"
        }));
        manifest["profiles"]["windows"]["ui"] = "custom".into();
        let bytes = serde_json::to_vec(&manifest).unwrap();
        let rows: Vec<serde_json::Value> =
            serde_json::from_str(&catalog(&bytes, "windows").unwrap()).unwrap();
        assert_eq!(rows.len(), manifest["plugins"].as_array().unwrap().len());
        assert_eq!(rows[0]["name"], "custom");
        assert_eq!(
            rows[0]["entry"],
            resolve(&bytes, "windows", "ui", 1).unwrap()
        );
        assert_eq!(rows[0]["enabled"], true);
        assert!(rows[1..].iter().all(|row| row["enabled"] == false));
        assert_eq!(rows[1]["id"], "ui.windows.wpf");
    }

    #[test]
    fn settings_and_entry_lookup_follow_cordis_activation_and_service_versions() {
        let mut package: serde_json::Value = serde_json::from_slice(PROFILE).unwrap();
        let selected = "ui.windows.wpf";
        for (platform, abi, entry, expected) in [
            ("macos", 1, "Other.dll", Err(-3)),
            ("windows", 1, "", Err(-3)),
            ("windows", 2, "Other.dll", Err(-3)),
            ("windows", 1, "Other.dll", Ok("Other.dll".to_string())),
        ] {
            let provider = package["plugins"]
                .as_array_mut()
                .unwrap()
                .iter_mut()
                .find(|p| p["id"] == selected)
                .unwrap();
            provider["platform"] = platform.into();
            provider["entry"] = entry.into();
            provider["abi"] = abi.into();
            let profile = serde_json::to_vec(&package).unwrap();
            let rows: Vec<serde_json::Value> =
                serde_json::from_str(&catalog(&profile, "windows").unwrap()).unwrap();
            assert_eq!(
                rows.iter().find(|p| p["id"] == selected).unwrap()["enabled"],
                expected.is_ok()
            );
            assert_eq!(resolve(&profile, "windows", "ui", 1), expected);
            if abi == 2 {
                assert_eq!(resolve(&profile, "windows", "ui", 2).unwrap(), entry);
            }
        }
        package["profiles"]["windows"]["ui"] = "missing".into();
        let profile = serde_json::to_vec(&package).unwrap();
        assert_eq!(resolve(&profile, "windows", "ui", 1), Err(-2));
        let rows: Vec<serde_json::Value> =
            serde_json::from_str(&catalog(&profile, "windows").unwrap()).unwrap();
        assert!(rows.iter().all(|p| p["enabled"] == false));
    }

    #[test]
    fn packaged_profiles_resolve_only_matching_services_and_abi() {
        for platform in ["windows", "macos", "android"] {
            assert!(resolve(PROFILE, platform, "ui", 1).is_ok());
            assert_eq!(resolve(PROFILE, platform, "ui", 2), Err(-3));
            assert_eq!(resolve(PROFILE, platform, "missing", 1), Err(-2));
        }
    }

    #[test]
    fn c_abi_reports_the_required_size_without_partial_writes() {
        let call = |profile: &[u8], output: &mut [u8]| unsafe {
            hp_resolve_v1(
                profile.as_ptr(),
                profile.len(),
                b"windows".as_ptr(),
                7,
                b"ui".as_ptr(),
                2,
                1,
                output.as_mut_ptr(),
                output.len(),
            )
        };
        let length = call(PROFILE, &mut []);
        let mut short = [0xaa];
        assert!(length > 1);
        assert_eq!(call(PROFILE, &mut short), length);
        assert_eq!(short, [0xaa]);
        let mut full = vec![0; length as usize];
        assert_eq!(call(PROFILE, &mut full), length);
        assert_eq!(
            String::from_utf8(full).unwrap(),
            resolve(PROFILE, "windows", "ui", 1).unwrap()
        );
        assert_eq!(call(b"bad json", &mut short), -1);
        assert_eq!(short, [0xaa]);
    }

    #[test]
    fn profile_can_replace_provider_without_changing_the_host() {
        let mut config: serde_json::Value = serde_json::from_slice(PROFILE).unwrap();
        config["profiles"]["windows"]["ui"] = "ui.android.compose".into();
        assert_eq!(
            resolve(&serde_json::to_vec(&config).unwrap(), "windows", "ui", 1),
            Err(-3)
        );
        let providers = config["plugins"].as_array_mut().unwrap();
        providers.push(serde_json::json!({"id":"other","platform":"windows","service":"ui","abi":1,"entry":"Example.CustomUi"}));
        config["profiles"]["windows"]["ui"] = "other".into();
        assert_eq!(
            resolve(&serde_json::to_vec(&config).unwrap(), "windows", "ui", 1).unwrap(),
            "Example.CustomUi"
        );
        let duplicate = config["plugins"][0].clone();
        config["plugins"].as_array_mut().unwrap().push(duplicate);
        assert_eq!(
            resolve(&serde_json::to_vec(&config).unwrap(), "windows", "ui", 1),
            Err(-1)
        );
    }
}
