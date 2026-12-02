//! Adapt Harness Portable's packaged manifest and native entry points to RH Cordis.
use rh_cordis::{Context, Manifest, Offer, Plugin, Runtime, Version, VersionReq};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashSet};
use std::sync::{Arc, Mutex};

#[derive(Deserialize)]
struct Package {
    version: u32,
    profiles: BTreeMap<String, BTreeMap<String, String>>,
    plugins: Vec<Descriptor>,
}

#[derive(Deserialize, Serialize)]
struct Descriptor {
    id: String,
    #[serde(default)]
    name: String,
    platform: String,
    service: String,
    abi: u32,
    entry: String,
}

struct EntryProvider {
    manifest: Manifest,
    entry: String,
}

impl Plugin for EntryProvider {
    fn manifest(&self) -> &Manifest {
        &self.manifest
    }

    fn activate(&self, ctx: &mut Context<'_>) -> rh_cordis::Result<()> {
        if self.entry.trim().is_empty() || self.entry.contains('\0') {
            return Err("Empty or invalid platform entry point".into());
        }
        ctx.provide(&self.manifest.provides[0].id, self.entry.clone())
    }
}

struct Host {
    source: Box<[u8]>,
    platform: String,
    plugins: Vec<Descriptor>,
    selected: BTreeMap<String, String>,
    runtime: Runtime,
}

impl Host {
    fn open(source: &[u8], platform: &str) -> Result<Self, i32> {
        if source.len() > 1024 * 1024 {
            return Err(-1);
        }
        let mut package: Package = serde_json::from_slice(source).map_err(|_| -1)?;
        let mut ids = HashSet::new();
        if package.version != 1
            || package
                .plugins
                .iter()
                .any(|p| p.id.is_empty() || !ids.insert(p.id.as_str()))
        {
            return Err(-1);
        }
        let mut selected = package.profiles.remove(platform).ok_or(-2)?;
        selected.retain(|_, id| ids.contains(id.as_str()));
        let mut runtime = Runtime::new([platform.to_owned()]);
        for descriptor in &mut package.plugins {
            if descriptor.name.trim().is_empty() {
                descriptor.name = descriptor.id.clone();
            }
            if selected.get(&descriptor.service) != Some(&descriptor.id) {
                continue;
            }
            // The package selects candidates. Cordis checks the platform capability,
            // activates each provider and publishes its versioned entry-point service.
            let mut manifest = Manifest::new(&descriptor.id, Version::new(1, 0, 0));
            manifest.capabilities.insert(descriptor.platform.clone());
            manifest.provides.push(Offer {
                id: descriptor.service.clone(),
                version: Version::new(descriptor.abi.into(), 0, 0),
                multi: false,
            });
            runtime
                .mount(Arc::new(EntryProvider {
                    manifest,
                    entry: descriptor.entry.clone(),
                }))
                .map_err(|_| -1)?;
        }
        Ok(Self {
            source: source.into(),
            platform: platform.into(),
            plugins: package.plugins,
            selected,
            runtime,
        })
    }

    fn with_entry<R>(
        &self,
        service: &str,
        abi: u32,
        read: impl FnOnce(&str) -> R,
    ) -> Result<R, i32> {
        if !self.selected.contains_key(service) {
            return Err(-2);
        }
        let required = VersionReq::parse(&format!("={abi}.0.0")).map_err(|_| -3)?;
        self.runtime
            .client()
            .bind(service, required)
            .with::<String, _>(|entry| Ok(read(entry)))
            .map_err(|_| -3)
    }

    fn catalog(&self) -> Result<String, i32> {
        #[derive(Serialize)]
        struct Row<'a> {
            #[serde(flatten)]
            plugin: &'a Descriptor,
            enabled: bool,
        }
        let active: HashSet<_> = self
            .selected
            .iter()
            .filter_map(|(service, id)| self.with_entry(service, 1, |_| id.as_str()).ok())
            .collect();
        let mut rows: Vec<_> = self
            .plugins
            .iter()
            .map(|plugin| Row {
                plugin,
                enabled: active.contains(plugin.id.as_str()),
            })
            .collect();
        rows.sort_by_key(|row| (!row.enabled, row.plugin.platform != self.platform));
        serde_json::to_string(&rows).map_err(|_| -1)
    }
}

// The C and JNI contracts pass the manifest by value. Reuse its runtime across
// startup and settings queries. A changed manifest receives a fresh runtime.
fn host(source: &[u8], platform: &str) -> Result<Arc<Host>, i32> {
    static CURRENT: Mutex<Option<Arc<Host>>> = Mutex::new(None);
    let mut current = CURRENT.lock().map_err(|_| -1)?;
    if let Some(host) = current.as_ref() {
        if host.platform == platform && &*host.source == source {
            return Ok(Arc::clone(host));
        }
    }
    let host = Arc::new(Host::open(source, platform)?);
    *current = Some(Arc::clone(&host));
    Ok(host)
}

pub(super) fn resolve(
    profile: &[u8],
    platform: &str,
    service: &str,
    abi: u32,
) -> Result<String, i32> {
    host(profile, platform)?.with_entry(service, abi, str::to_owned)
}

pub(super) fn catalog(profile: &[u8], platform: &str) -> Result<String, i32> {
    host(profile, platform)?.catalog()
}
