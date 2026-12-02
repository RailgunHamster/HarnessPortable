use serde::Deserialize;
use std::collections::{BTreeMap, HashSet};

#[derive(Deserialize)]
struct Manifest {
    version: u32,
    profiles: BTreeMap<String, BTreeMap<String, String>>,
    plugins: Vec<Plugin>,
}

#[derive(Deserialize)]
struct Plugin {
    id: String,
    platform: String,
    service: String,
    abi: u32,
    entry: String,
}

fn resolve(profile: &[u8], platform: &str, service: &str, abi: u32) -> Result<String, i32> {
    if profile.len() > 1024 * 1024 {
        return Err(-1);
    }
    let manifest: Manifest = serde_json::from_slice(profile).map_err(|_| -1)?;
    let mut ids = HashSet::new();
    if manifest.version != 1
        || manifest
            .plugins
            .iter()
            .any(|p| p.id.is_empty() || !ids.insert(&p.id))
    {
        return Err(-1);
    }
    let selected = manifest
        .profiles
        .get(platform)
        .and_then(|slots| slots.get(service))
        .ok_or(-2)?;
    let plugin = manifest
        .plugins
        .iter()
        .find(|p| &p.id == selected)
        .ok_or(-2)?;
    if plugin.platform != platform
        || plugin.service != service
        || plugin.abi != abi
        || plugin.entry.trim().is_empty()
        || plugin.entry.contains('\0')
    {
        return Err(-3);
    }
    Ok(plugin.entry.clone())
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
    if !output.is_null() && capacity >= entry.len() {
        std::ptr::copy_nonoverlapping(entry.as_ptr(), output, entry.len());
    }
    entry.len() as i32
}

#[cfg(target_os = "android")]
mod android {
    use super::resolve;
    use jni::{
        objects::{JByteArray, JObject},
        sys::jstring,
        JNIEnv,
    };

    #[no_mangle]
    pub extern "system" fn Java_com_harness_portable_PlatformUi_resolve(
        mut env: JNIEnv,
        _this: JObject,
        profile: JByteArray,
    ) -> jstring {
        let result = env
            .convert_byte_array(profile)
            .map_err(|_| -1)
            .and_then(|bytes| resolve(&bytes, "android", "ui", 1))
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
