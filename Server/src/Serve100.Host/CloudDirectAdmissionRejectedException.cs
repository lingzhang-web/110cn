namespace Serve100.Host;

internal sealed class CloudDirectAdmissionRejectedException(string message) : IOException(message);
