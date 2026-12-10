using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FluentAssertions;
using JetBrains.Annotations;
using SharpTorrent.P2P;
using SharpTorrent.Tracker.Udp;
using Xunit;
using static SharpTorrent.Utils.Utils;

namespace SharpTorrent.Tests.Tracker;

[TestSubject(typeof(UdpTrackerAnnounceResponse))]
public class UdpTrackerAnnounceResponseTest
{
    [Fact]
    public void UdpTrackerAnnounceResponse_TestConstructorWithValidResponseBytes_ReturnAnnounceResponse()
    {
        // given
        var myTransactionId = (uint) RandomNumberGenerator.GetInt32(1,int.MaxValue);
        var expectedPeers = new ConcurrentDictionary<IPEndPoint, Peer>();
        
        expectedPeers.TryAdd(new IPEndPoint(IPAddress.Parse("192.168.1.10"), 6881), new Peer(null, IPAddress.Parse("192.168.1.10"), 6881));
        expectedPeers.TryAdd(new IPEndPoint(IPAddress.Parse("203.0.113.45"), 51413), new Peer (null, IPAddress.Parse("203.0.113.45"), 51413));
        expectedPeers.TryAdd(new IPEndPoint(IPAddress.Parse("198.51.100.23"), 49152), new Peer(null, IPAddress.Parse("198.51.100.23"), 49152));
        
        var expected = new UdpTrackerAnnounceResponse(myTransactionId, 12, expectedPeers);

        // 1 is the Action
        var input = new byte[] {0,0,0,1 }
            .Concat(ReverseIfLittleEndian(BitConverter.GetBytes(myTransactionId)))
            .Concat(ReverseIfLittleEndian(BitConverter.GetBytes(expected.Interval)))
            .Concat(new byte[]{0,0,0,0,0,0,0,0})
            .Concat(expected.Peers.SelectMany(peer => Peer.SerializePeer(peer.Value)))
            .ToArray();
        
        // when
        var actual = UdpTrackerAnnounceResponse.Parse(expected.TransactionId, input, AddressFamily.InterNetwork);
        // then
        actual.Value.Should().BeEquivalentTo(expected);
    }
    
    [Fact]
    public void UdpTrackerAnnounceResponse_TestConstructorWithValidResponseBytesWithIpv6_ReturnAnnounceResponse()
    {
        var myTransactionId = (uint) RandomNumberGenerator.GetInt32(1,int.MaxValue);
        var expectedPeers = new ConcurrentDictionary<IPEndPoint, Peer>();
        
        expectedPeers.TryAdd(new IPEndPoint(IPAddress.Parse("2001:db8:3333:4444:5555:6666:7777:8888"), 6882), new Peer(null, IPAddress.Parse("2001:db8:3333:4444:5555:6666:7777:8888"), 6882));
        expectedPeers.TryAdd(new IPEndPoint(IPAddress.Parse("2001:0db8:85a3:0000:0000:8a2e:0370:7334"), 6883), new Peer(null, IPAddress.Parse("2001:0db8:85a3:0000:0000:8a2e:0370:7334"), 6883));
        
        var expected = new UdpTrackerAnnounceResponse(myTransactionId, 12, expectedPeers);

        // 1 is the Action
        var input = new byte[] {0,0,0,1 }
            .Concat(ReverseIfLittleEndian(BitConverter.GetBytes(myTransactionId)))
            .Concat(ReverseIfLittleEndian(BitConverter.GetBytes(expected.Interval)))
            .Concat(new byte[]{0,0,0,0,0,0,0,0})
            .Concat(expected.Peers.SelectMany(peer => Peer.SerializePeer(peer.Value)))
            .ToArray();
        
        var actual = UdpTrackerAnnounceResponse.Parse(expected.TransactionId, input, AddressFamily.InterNetworkV6);
        actual.Value.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void UdpTrackerAnnounceResponse_TestConstructorWithResponseBytesLessThanTwenty_ReturnAnnounceResponseWithFailureReason()
    {
        const int interval = 11;
        var intervalBytes = BitConverter.GetBytes(interval);
        var actual = UdpTrackerAnnounceResponse.Parse(11, intervalBytes, AddressFamily.InterNetwork);
        var error = actual.Value.Should().BeOfType<UdpTrackerError>().Subject;
        error.Kind.Should().Be(UdpTrackerErrorKind.InvalidResponse);
        error.Message.Should().Contain("expected at least 20 bytes");
    }

    [Fact]
    public void UdpTrackerAnnounceResponse_TestConstructorWithResponseWithInvalidPeers_ReturnAnnounceResponseWithFailureReason()
    {
        var myTransactionId = (uint) 32;
        // bytes should be at least 20 and for IP of the peers to be properly parsed they should also be a multiple of 6
        // the Peer class is going to return an exception because here the bytes are 22
        byte[] arr = [0, 0, 0, 1, 0, 0, 0, 32, 33, 11, 22, 33, 11, 22, 33, 11, 22, 33, 19, 20, 21, 22];
        var actual = UdpTrackerAnnounceResponse.Parse(myTransactionId, arr, AddressFamily.InterNetwork);

        var error = actual.Value.Should().BeOfType<UdpTrackerError>().Subject;
        error.Kind.Should().Be(UdpTrackerErrorKind.InvalidResponse);
        error.Message.Should().Contain("malformed peers");
    }
}