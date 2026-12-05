using System.Diagnostics;
using OpenTelemetry;

namespace Microsoft.Extensions.Hosting;

/** Keeps route templates, method, status and trace relationships while removing identifying HTTP metadata. */
internal sealed class HttpTracePrivacyProcessor : BaseProcessor<Activity>
{
    /**
     * Removes raw paths, query values and client identity before a trace is exported.
     * @param activity The completed HTTP activity.
     */
    public override void OnEnd(Activity activity)
    {
        activity.SetTag("url.full", null);
        activity.SetTag("url.path", null);
        activity.SetTag("url.query", null);
        activity.SetTag("client.address", null);
        activity.SetTag("network.peer.address", null);
        activity.SetTag("user_agent.original", null);
    }
}
