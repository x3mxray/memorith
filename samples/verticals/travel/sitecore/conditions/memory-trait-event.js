(function () {
  const eventType = "MEMORITH_TRAITS";
  const key = "memoryTravelParty";
  const expected = "[[expected value | enum(Family, Couple, Friends, Solo) | Family | { required: true }]]";

  const sessions = Array.isArray(profile?.sessions) ? profile.sessions : [];
  let latestEvent = null;
  let latestCreatedAt = "";

  for (const session of sessions) {
    const events = Array.isArray(session?.events) ? session.events : [];

    for (const event of events) {
      if (!event || event.type !== eventType) {
        continue;
      }

      const createdAt = typeof event.createdAt === "string" ? event.createdAt : "";
      if (latestEvent === null || createdAt > latestCreatedAt) {
        latestEvent = event;
        latestCreatedAt = createdAt;
      }
    }
  }

  if (latestEvent === null) {
    return false;
  }

  const customData = latestEvent.customData && typeof latestEvent.customData === "object"
    ? latestEvent.customData
    : {};
  const ext = customData.ext && typeof customData.ext === "object"
    ? customData.ext
    : latestEvent.ext && typeof latestEvent.ext === "object"
      ? latestEvent.ext
      : customData;
  const value = ext[key];

  if (typeof value !== "string") {
    return false;
  }

  const normalizedValue = value.trim().toLowerCase();
  const normalizedExpected = expected.trim().toLowerCase();

  return normalizedValue === normalizedExpected;
})();
