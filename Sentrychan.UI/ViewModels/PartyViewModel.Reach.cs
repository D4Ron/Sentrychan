using Microsoft.Extensions.Logging;
using ReactiveUI;
using Sentrychan.Core.Party;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>A way for guests to reach a room that runs on this computer. No address: through the router, to be asked first.</summary>
public sealed record PartyWay(ReachAddress? Reach)
{
    public string Label => Reach?.Label ?? "The internet, through your router";
    public string Hint => Reach?.Kind switch
    {
        ReachKind.Home => "For people in your house. They find the room by themselves.",
        ReachKind.Vpn => $"For everyone in your {Reach.Name} network.",
        ReachKind.Internet => "This computer is on the internet without a router in between.",
        _ => "Your router is asked to let friends in while the room is open. No VPN, no account and no server in between. The code shows your internet address to whoever has it.",
    };
}

/// <summary>
/// How guests get to the room and to the host's copy. An online room needs nothing set up; the host's
/// computer is only asked for its file. A direct room runs on the host's computer altogether.
/// </summary>
public sealed partial class PartyViewModel
{
    private const string ShareOnlineKey = "PartyShareOnline";

    private PartyDoor? _door;
    private PartyOffer? _playedOffer;
    private bool _offerFailed;

    // ── A direct room: which way ───────────────────────────────────

    public ObservableCollection<PartyWay> Ways { get; } = [];
    private PartyWay? _way;
    public PartyWay? Way
    {
        get => _way;
        set { this.RaiseAndSetIfChanged(ref _way, value); this.RaisePropertyChanged(nameof(ReachHint)); }
    }

    private void ShowWays()
    {
        var keep = Way;
        Ways.Clear();
        foreach (var a in PartyReach.List()) Ways.Add(new(a));
        if (Ways.All(w => w.Reach!.Kind != ReachKind.Internet)) Ways.Add(new PartyWay(null as ReachAddress));
        // The nearest one, unless another was picked before; its address may have changed since.
        Way = keep == null ? Ways[0] : Ways.FirstOrDefault(w => w == keep) ?? Ways.FirstOrDefault(w => w.Reach?.Kind == keep.Reach?.Kind) ?? Ways[0];
    }

    /// <summary>Opens the room on this computer and says under which code it's found. Throws a <see cref="NoWayException"/> with the reason.</summary>
    private async Task<PartyCode> OpenDirectAsync()
    {
        _relay = await PartyRelay.StartAsync(_log);
        if (ShareFile) _relay.SharedFile = _myFile;
        if (Way is { Reach: null })
        {
            _door = await PartyDoor.OpenAsync(_relay.Port, _log);
            if (_door.Address is not { } outside) throw new NoWayException(_door.Text);
            _relay.ServesPlain = false; // over the internet the file goes sealed, or not at all
            return _relay.CodeFor(IPAddress.Loopback).At(outside);
        }
        var code = _relay.CodeFor(Way?.Reach?.Address ?? IPAddress.Loopback);
        var other = Ways.FirstOrDefault(w => w.Reach != null && w != Way && w.Reach.Kind == ReachKind.Vpn);
        OtherCode = other != null ? _relay.CodeFor(other.Reach!.Address).ToString() : null;
        return code;
    }

    private sealed class NoWayException(string why) : Exception(why);

    // ── The host's copy ────────────────────────────────────────────

    private bool _shareOnline;
    /// <summary>In an online room, for friends without the episode. Off until asked for: it uses the host's upload.</summary>
    public bool ShareOnline { get => _shareOnline; set => this.RaiseAndSetIfChanged(ref _shareOnline, value); }

    public bool IsSharing
    {
        get => _relay != null && (_room?.Code.IsDirect == true ? ShareFile : ShareOnline);
        set { if (value != IsSharing) _ = SetSharingAsync(value); }
    }

    private string? _shareNote;
    /// <summary>Whether friends outside this house can get to the copy.</summary>
    public string? ShareNote { get => _shareNote; private set => this.RaiseAndSetIfChanged(ref _shareNote, value); }

    private async Task SetSharingAsync(bool on)
    {
        if (_room is not { IsHost: true } room) return;
        try
        {
            if (room.Code.IsDirect)
            {
                ShareFile = on;
                if (_relay != null) _relay.SharedFile = on ? _myFile : null;
            }
            else
            {
                ShareOnline = on;
                await using (var db = await _dbFactory.CreateDbContextAsync()) await SaveAsync(db, (ShareOnlineKey, on ? "true" : "false"));
                if (on && _relay == null)
                {
                    ShareNote = "Asking your router to let friends in…";
                    var relay = await PartyRelay.StartAsync(_log, room: room.Code);
                    if (_room != room) { await relay.DisposeAsync(); return; }
                    _relay = relay;
                    _relay.SharedFile = _myFile;
                    await OfferAsync(room); // at home and on a VPN it can start right away
                    var door = await PartyDoor.OpenAsync(relay.Port, _log);
                    if (_room != room || _relay != relay) { await door.DisposeAsync(); return; }
                    _door = door;
                    ShareNote = door.State == DoorState.Open ? door.Text
                        : door.Text + " Friends on your network, or on a VPN you both use, can still watch your copy.";
                }
                else if (!on)
                {
                    var (relay, door) = (_relay, _door);
                    (_relay, _door, ShareNote) = (null, null, null);
                    if (door != null) await door.DisposeAsync();
                    if (relay != null) await relay.DisposeAsync();
                }
            }
            if (_room == room) await OfferAsync(room);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "The host's copy couldn't be shared");
            ShareNote = "Your copy couldn't be shared. Another program may be in the way.";
        }
        this.RaisePropertyChanged(nameof(IsSharing));
    }

    /// <summary>Tells the room where the copy is, or that there is none.</summary>
    private Task OfferAsync(PartySession room)
    {
        var at = new List<IPEndPoint>();
        if (_relay is { } relay)
        {
            at.AddRange(PartyReach.List(ipv6: true).Select(a => new IPEndPoint(a.Address, relay.Port)));
            if (_door?.Address is { } outside) at.Add(outside);
        }
        return room.SetOfferAsync(_relay?.OfferAt(at));
    }

    /// <summary>Guest: the host's copy, over whichever way answers first.</summary>
    private async Task<bool> OpenOfferAsync(PartySession room, PartyMedia media)
    {
        if (room.Offer is not { } offer || room.IsHost) return false;
        var stream = await PartyShareStream.ConnectAsync(offer, room.Code, _log);
        _offerFailed = stream == null;
        if (stream == null) return false;
        if (_room != room || room.Media != media) { await stream.DisposeAsync(); return true; }
        _playedOffer = offer;
        await OpenAsync("", stream);
        return true;
    }

    /// <summary>The copy we were watching isn't the host's any more: they left, stopped sharing or took another file.</summary>
    private void CheckOffer(PartySession room)
    {
        if (!Player.IsRemote || _playedOffer == null || _playedOffer.IsSameFile(room.Offer) || room.Media is not { } media) return;
        _playedOffer = null;
        Player.Close();
        _ = AgainAsync();

        async Task AgainAsync()
        {
            await room.ReportAsync(hasVideo: false);
            if (_room == room) await FindVideoAsync(media);
        }
    }
}
