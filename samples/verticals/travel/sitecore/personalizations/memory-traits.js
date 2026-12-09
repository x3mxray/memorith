// API response template of a SitecoreAI headless personalization (suggested friendly id `memorith_traits`).
// It returns the visitor's MEMORITH_TRAITS events with their trait values, so one can check what
// Memorith's CdpSync `event` sink wrote. `visitor_inspector` (Skywings) returns only event types and names.
// Run it with: POST https://edge-platform.sitecorecloud.io/v1/personalize/v2/callFlows?siteId=<analytics identifier>
// (header x-sitecore-contextid: <Live context id>; body { clientKey: "", channel: "web", pointOfSale: "default",
// browserId, friendlyId: "memorith_traits" }). Paste everything below this header into SitecoreAI.
(function () {
  var eventType = "MEMORITH_TRAITS";
  var maxEvents = 10;

  var sessions = Array.isArray(profile?.sessions) ? profile.sessions : [];
  var events = [];

  for (var i = 0; i < sessions.length; i += 1) {
    var session = sessions[i];
    var sessionEvents = Array.isArray(session?.events) ? session.events : [];

    for (var j = 0; j < sessionEvents.length; j += 1) {
      var event = sessionEvents[j];
      if (!event || event.type !== eventType) {
        continue;
      }

      var customData = event.customData && typeof event.customData === "object" ? event.customData : {};
      var ext = customData.ext && typeof customData.ext === "object"
        ? customData.ext
        : event.ext && typeof event.ext === "object"
          ? event.ext
          : customData;

      events.push({
        id: event.id ?? null,
        sessionId: session?.id ?? null,
        createdAt: typeof event.createdAt === "string" ? event.createdAt : null,
        traits: ext
      });
    }
  }

  events.sort(function (a, b) {
    var aTime = a.createdAt ? Date.parse(a.createdAt) : 0;
    var bTime = b.createdAt ? Date.parse(b.createdAt) : 0;
    return bTime - aTime;
  });

  return {
    profileId: profile?.id ?? null,
    eventType: eventType,
    eventCount: events.length,
    latest: events.length > 0 ? events[0] : null,
    events: events.slice(0, maxEvents)
  };
})();
