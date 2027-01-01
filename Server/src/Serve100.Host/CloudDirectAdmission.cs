using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Serve100.Host;

/// <summary>TLS and launch proof run before the existing connection lifecycle. Caller owns the certificate.</summary>
public sealed class CloudDirectAdmission
{
    private readonly X509Certificate2 certificate;
    private readonly byte[] key;
    private readonly bool nativeTownProfile140;
    private readonly TimeSpan authenticationTimeout;

    public CloudDirectAdmission(X509Certificate2 certificate,byte[] key,bool nativeTownProfile140=false,TimeSpan? authenticationTimeout=null)
    {
        if(key.Length!=32)throw new ArgumentException("A 32-byte gateway key is required.",nameof(key));
        if(!certificate.HasPrivateKey||certificate.NotAfter.ToUniversalTime()<=DateTime.UtcNow||certificate.NotBefore.ToUniversalTime()>DateTime.UtcNow)
            throw new ArgumentException("The TLS certificate must be valid and include its private key.",nameof(certificate));
        this.authenticationTimeout=authenticationTimeout??TimeSpan.FromSeconds(5);
        if(this.authenticationTimeout<=TimeSpan.Zero||this.authenticationTimeout>TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(authenticationTimeout));
        this.certificate=certificate;this.key=(byte[])key.Clone();this.nativeTownProfile140=nativeTownProfile140;
    }

    public async Task<(SslStream Stream,string Account)> AuthenticateAsync(Socket socket,CancellationToken cancellation)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(authenticationTimeout);
        var stream=new SslStream(new NetworkStream(socket,ownsSocket:false),leaveInnerStreamOpen:false);
        string stage="TLS handshake";
        try
        {
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate=certificate,ClientCertificateRequired=false,
                EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13,AllowRenegotiation=false
            },timeout.Token);
            stage="launch grant read";
            byte[] header=new byte[CloudDirectTicket.MaximumBytes];int size=0;
            while(size<header.Length)
            {
                int read=await stream.ReadAsync(header.AsMemory(size,1),timeout.Token);
                if(read==0)throw new CloudDirectAdmissionRejectedException("Direct launch grant missing.");
                if(header[size++]==(byte)'\n')break;
            }
            string account;
            try { account=CloudDirectTicket.Verify(key,header.AsSpan(0,size),DateTimeOffset.UtcNow).Account; }
            catch(InvalidDataException rejected)
            {
                // Verify emits only fixed diagnostic categories. No grant bytes are logged.
                throw new CloudDirectAdmissionRejectedException(rejected.Message);
            }
            // The nonce names a launch grant. Native channel changes intentionally reuse it.
            // TLS protects this bearer; no per-connection replay registry or second account owner.
            byte[] accepted=Encoding.ASCII.GetBytes(CloudDirectTicket.Accepted);
            if(nativeTownProfile140)accepted[^2]=(byte)'1';
            stage="acceptance write";
            await stream.WriteAsync(accepted,timeout.Token);
            return(stream,account);
        }
        catch(Exception ex)
        {
            await stream.DisposeAsync();
            if(!cancellation.IsCancellationRequested)
            {
                switch(ex)
                {
                    case CloudDirectAdmissionRejectedException:
                        throw;
                    case AuthenticationException:
                        throw new CloudDirectAdmissionRejectedException("TLS handshake failed.");
                    case OperationCanceledException:
                    case IOException when timeout.IsCancellationRequested:
                        throw new CloudDirectAdmissionRejectedException($"Authentication timed out during {stage}.");
                    case IOException or SocketException:
                        throw new CloudDirectAdmissionRejectedException("Peer disconnected during admission.");
                }
            }
            throw;
        }
    }
}
