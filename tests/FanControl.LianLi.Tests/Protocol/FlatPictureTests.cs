using System;
using FanControl.LianLi.Protocol;
using Xunit;

namespace FanControl.LianLi.Tests.Protocol;

/// <summary>Telling SpaceDeck's black picture from one with something on it, without decoding either.</summary>
public class FlatPictureTests {
    private const int Length = 4211;

    // The start of the picture SpaceDeck's collector sends (480x480, quality 85); the rest of it repeats.
    private static readonly byte[] Start = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wCEAAUDBAQEAwUEBAQFBQUGBwwIBwcHBw8LCwkMEQ8SEhEPERETFhwXExQaFRERGCEYGh0dHx8fExciJC"
            + "IeJBweHx4BBQUFBwYHDggIDh4UERQeHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHv/AABEIAeAB4AMB"
            + "IgACEQEDEQH/xAGiAAABBQEBAQEBAQAAAAAAAAAAAQIDBAUGBwgJCgsQAAIBAwMCBAMFBQQEAAABfQECAwAEEQUSITFBBhNRYQcicRQygZGhCC"
            + "NCscEVUtHwJDNicoIJChYXGBkaJSYnKCkqNDU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6g4SFhoeIiYqSk5SVlpeYmZqi"
            + "o6Slpqeoqaqys7S1tre4ubrCw8TFxsfIycrS09TV1tfY2drh4uPk5ebn6Onq8fLz9PX29/j5+gEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQ"
            + "oLEQACAQIEBAMEBwUEBAABAncAAQIDEQQFITEGEkFRB2FxEyIygQgUQpGhscEJIzNS8BVictEKFiQ04SXxFxgZGiYnKCkqNTY3ODk6Q0RFRkdI"
            + "SUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqCg4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfIycrS09TV1tfY2dri4+"
            + "Tl5ufo6ery8/T19vf4+fr/2gAMAwEAAhEDEQA/APjK");

    private static readonly byte[] Repeated = { 0x8A, 0x28, 0xA0, 0x02 };

    /// <summary>The collector's black picture, byte for byte.</summary>
    internal static byte[] Black() {
        var jpeg = new byte[Length];
        Start.CopyTo(jpeg, 0);
        for (int at = Start.Length; at < Length; at++) {
            jpeg[at] = Repeated[(at - Start.Length) % Repeated.Length];
        }

        jpeg[^3] = 0x0F;
        jpeg[^2] = 0xFF;
        jpeg[^1] = 0xD9;
        return jpeg;
    }

    [Fact]
    public void TheCollectorsBlackPicture_IsFlat() => Assert.True(FlatPicture.Is(Black()));

    [Theory]
    [InlineData(700)]
    [InlineData(2500)]
    [InlineData(4100)]
    public void AnythingOnIt_IsNotFlat(int at) {
        byte[] jpeg = Black();
        jpeg[at] ^= 0x10;
        Assert.False(FlatPicture.Is(jpeg));
    }

    [Fact]
    public void WhatCannotBeRead_IsNotFlat() {
        Assert.False(FlatPicture.Is(Array.Empty<byte>()));
        Assert.False(FlatPicture.Is(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }));
        Assert.False(FlatPicture.Is(new byte[5000]));                       // no scan
        Assert.False(FlatPicture.Is(Black()[..900]));                       // too little of one
        Assert.False(FlatPicture.Is(new byte[] { 0xFF, 0xD8, 0xFF, 0xDA, 0xFF, 0xFF, 0xFF })); // a length past the end
        Assert.Throws<ArgumentNullException>(() => FlatPicture.Is(null!));
    }
}
