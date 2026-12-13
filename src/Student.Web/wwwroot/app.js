// Stage 2 Skeleton: enforces monotonic capacityVersion guard (Mục 8.4)
const courseVersions = new Map();

export function shouldApplyCourseUpdate(courseId, incomingVersion) {
  const current = courseVersions.get(courseId) ?? -1;
  if (incomingVersion <= current) {
    return false;
  }
  courseVersions.set(courseId, incomingVersion);
  return true;
}

export async function loadRuntimeConfig() {
  const res = await fetch('/config.json');
  return res.json();
}
