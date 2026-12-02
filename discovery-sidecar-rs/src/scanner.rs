use std::collections::HashSet;
use std::io::ErrorKind;
use std::net::{IpAddr, Ipv4Addr};
use std::time::{Duration, Instant};

use anyhow::{anyhow, Context, Result};
use ipnet::Ipv4Net;
use pnet::datalink::{self, Channel, Config, DataLinkReceiver, DataLinkSender, MacAddr};
use pnet::packet::arp::{ArpHardwareTypes, ArpOperations, ArpPacket, MutableArpPacket};
use pnet::packet::ethernet::{EtherTypes, EthernetPacket, MutableEthernetPacket};
use pnet::packet::Packet;

const ETHERNET_HEADER_LEN: usize = 14;
const ARP_PACKET_LEN: usize = 42;
const READ_TIMEOUT: Duration = Duration::from_millis(200);
const RECEIVE_WINDOW: Duration = Duration::from_secs(2);

pub(crate) fn arp_sweep(iface_name: &str, subnet: Ipv4Net) -> Result<Vec<(Ipv4Addr, String)>> {
    let interface = datalink::interfaces()
        .into_iter()
        .find(|interface| interface.name == iface_name)
        .ok_or_else(|| anyhow!("network interface {iface_name} not found"))?;

    let source_mac = interface
        .mac
        .ok_or_else(|| anyhow!("network interface {iface_name} has no MAC address"))?;

    let source_ip = interface
        .ips
        .iter()
        .find_map(|network| match network.ip() {
            IpAddr::V4(ip) if subnet.contains(&ip) => Some(ip),
            _ => None,
        })
        .ok_or_else(|| anyhow!("network interface {iface_name} has no IPv4 address in {subnet}"))?;

    let mut config = Config::default();
    config.read_timeout = Some(READ_TIMEOUT);
    config.write_timeout = Some(READ_TIMEOUT);
    config.promiscuous = false;

    let (mut sender, mut receiver) =
        match datalink::channel(&interface, config).context("open raw datalink channel")? {
            Channel::Ethernet(sender, receiver) => (sender, receiver),
            _ => return Err(anyhow!("unsupported datalink channel type")),
        };

    send_requests(sender.as_mut(), source_mac, source_ip, subnet)?;
    collect_replies(receiver.as_mut(), source_mac, source_ip, subnet)
}

fn send_requests(
    sender: &mut dyn DataLinkSender,
    source_mac: MacAddr,
    source_ip: Ipv4Addr,
    subnet: Ipv4Net,
) -> Result<()> {
    for target_ip in subnet.hosts() {
        let mut packet = [0u8; ARP_PACKET_LEN];
        {
            let mut ethernet = MutableEthernetPacket::new(&mut packet)
                .ok_or_else(|| anyhow!("ethernet packet buffer is too small"))?;
            ethernet.set_destination(MacAddr::broadcast());
            ethernet.set_source(source_mac);
            ethernet.set_ethertype(EtherTypes::Arp);
        }
        {
            let mut arp = MutableArpPacket::new(&mut packet[ETHERNET_HEADER_LEN..])
                .ok_or_else(|| anyhow!("arp packet buffer is too small"))?;
            arp.set_hardware_type(ArpHardwareTypes::Ethernet);
            arp.set_protocol_type(EtherTypes::Ipv4);
            arp.set_hw_addr_len(6);
            arp.set_proto_addr_len(4);
            arp.set_operation(ArpOperations::Request);
            arp.set_sender_hw_addr(source_mac);
            arp.set_sender_proto_addr(source_ip);
            arp.set_target_hw_addr(MacAddr::zero());
            arp.set_target_proto_addr(target_ip);
        }

        match sender.send_to(&packet, None) {
            Some(Ok(())) => {}
            Some(Err(error)) => {
                return Err(error).with_context(|| format!("send ARP request to {target_ip}"));
            }
            None => {
                return Err(anyhow!(
                    "datalink sender rejected ARP request to {target_ip}"
                ))
            }
        }
    }
    Ok(())
}

fn collect_replies(
    receiver: &mut dyn DataLinkReceiver,
    source_mac: MacAddr,
    source_ip: Ipv4Addr,
    subnet: Ipv4Net,
) -> Result<Vec<(Ipv4Addr, String)>> {
    let deadline = Instant::now() + RECEIVE_WINDOW;
    let mut hosts: HashSet<(Ipv4Addr, MacAddr)> = HashSet::new();

    while Instant::now() < deadline {
        match receiver.next() {
            Ok(frame) => {
                if let Some(host) = parse_reply(frame, source_mac, source_ip, subnet) {
                    hosts.insert(host);
                }
            }
            Err(error) if matches!(error.kind(), ErrorKind::TimedOut | ErrorKind::WouldBlock) => {
                continue;
            }
            Err(error) => return Err(error).context("read ARP reply"),
        }
    }

    let mut hosts = hosts
        .into_iter()
        .map(|(ip, mac)| (ip, mac.to_string()))
        .collect::<Vec<_>>();
    hosts.sort();
    Ok(hosts)
}

fn parse_reply(
    frame: &[u8],
    source_mac: MacAddr,
    source_ip: Ipv4Addr,
    subnet: Ipv4Net,
) -> Option<(Ipv4Addr, MacAddr)> {
    let ethernet = EthernetPacket::new(frame)?;
    if ethernet.get_ethertype() != EtherTypes::Arp {
        return None;
    }

    let arp = ArpPacket::new(ethernet.payload())?;
    if arp.get_operation() != ArpOperations::Reply {
        return None;
    }

    let sender_mac = arp.get_sender_hw_addr();
    let sender_ip = arp.get_sender_proto_addr();
    if !sender_mac.is_unicast() || sender_mac.is_zero() || sender_ip.is_unspecified() {
        return None;
    }
    if sender_ip == source_ip || !subnet.contains(&sender_ip) {
        return None;
    }
    if arp.get_target_hw_addr() != source_mac || arp.get_target_proto_addr() != source_ip {
        return None;
    }

    Some((sender_ip, sender_mac))
}

#[cfg(test)]
mod tests {
    use super::*;
    use pnet::packet::arp::ArpOperation;

    fn reply_frame(
        sender_ip: Ipv4Addr,
        sender_mac: MacAddr,
        target_ip: Ipv4Addr,
        target_mac: MacAddr,
        operation: ArpOperation,
    ) -> Vec<u8> {
        let mut frame = vec![0u8; ARP_PACKET_LEN];
        {
            let mut ethernet = MutableEthernetPacket::new(&mut frame).unwrap();
            ethernet.set_destination(target_mac);
            ethernet.set_source(sender_mac);
            ethernet.set_ethertype(EtherTypes::Arp);
        }
        {
            let mut arp = MutableArpPacket::new(&mut frame[ETHERNET_HEADER_LEN..]).unwrap();
            arp.set_hardware_type(ArpHardwareTypes::Ethernet);
            arp.set_protocol_type(EtherTypes::Ipv4);
            arp.set_hw_addr_len(6);
            arp.set_proto_addr_len(4);
            arp.set_operation(operation);
            arp.set_sender_hw_addr(sender_mac);
            arp.set_sender_proto_addr(sender_ip);
            arp.set_target_hw_addr(target_mac);
            arp.set_target_proto_addr(target_ip);
        }
        frame
    }

    #[test]
    fn parses_arp_reply_addressed_to_this_host() {
        let source_mac = MacAddr::new(0x02, 0x00, 0x00, 0x00, 0x00, 0x01);
        let source_ip = "192.168.1.10".parse::<Ipv4Addr>().unwrap();
        let sender_mac = MacAddr::new(0xa0, 0xd3, 0xc1, 0x14, 0x8e, 0x22);
        let sender_ip = "192.168.1.42".parse::<Ipv4Addr>().unwrap();
        let subnet = "192.168.1.0/24".parse::<Ipv4Net>().unwrap();
        let frame = reply_frame(
            sender_ip,
            sender_mac,
            source_ip,
            source_mac,
            ArpOperations::Reply,
        );

        assert_eq!(
            parse_reply(&frame, source_mac, source_ip, subnet),
            Some((sender_ip, sender_mac))
        );
    }

    #[test]
    fn ignores_requests_gratuitous_replies_and_foreign_subnets() {
        let source_mac = MacAddr::new(0x02, 0x00, 0x00, 0x00, 0x00, 0x01);
        let source_ip = "192.168.1.10".parse::<Ipv4Addr>().unwrap();
        let sender_mac = MacAddr::new(0xa0, 0xd3, 0xc1, 0x14, 0x8e, 0x22);
        let sender_ip = "192.168.1.42".parse::<Ipv4Addr>().unwrap();
        let subnet = "192.168.1.0/24".parse::<Ipv4Net>().unwrap();

        let request = reply_frame(
            sender_ip,
            sender_mac,
            source_ip,
            source_mac,
            ArpOperations::Request,
        );
        let gratuitous = reply_frame(
            sender_ip,
            sender_mac,
            sender_ip,
            sender_mac,
            ArpOperations::Reply,
        );
        let foreign = "10.0.0.9".parse::<Ipv4Addr>().unwrap();
        let foreign_reply = reply_frame(
            foreign,
            sender_mac,
            source_ip,
            source_mac,
            ArpOperations::Reply,
        );

        assert_eq!(parse_reply(&request, source_mac, source_ip, subnet), None);
        assert_eq!(
            parse_reply(&gratuitous, source_mac, source_ip, subnet),
            None
        );
        assert_eq!(
            parse_reply(&foreign_reply, source_mac, source_ip, subnet),
            None
        );
    }
}
