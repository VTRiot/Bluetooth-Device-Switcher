package com.btds.probe;

import java.security.SecureRandom;
import java.text.Normalizer;
import java.time.Instant;
import java.time.ZoneId;
import java.time.format.DateTimeFormatter;
import java.util.Locale;

record PeerInvite(String sender, String recipient, String key, String label, long expires) {
    private static final String HEADER = "BTDS-INVITE-1";
    private static final long LIFETIME_SECONDS = 1800;
    static final int MAX_BYTES = 1024;
    enum Registration { NEW, SAME, DIFFERENT }

    PeerInvite {
        PeerLink.tailAddress(sender);
        PeerLink.tailAddress(recipient);
        if (sender.equals(recipient) || !key.matches("[0-9a-f]{64}") || label.isEmpty() || label.length() > 80
                || label.chars().anyMatch(Character::isISOControl)) throw new IllegalArgumentException();
    }

    static PeerInvite create(String sender, String recipient, String label) {
        return create(sender, recipient, label, null);
    }

    static PeerInvite create(String sender, String recipient, String label, byte[] secret) {
        if (secret == null) {
            secret = new byte[32];
            new SecureRandom().nextBytes(secret);
        }
        return new PeerInvite(sender, recipient, hex(secret), label.trim(),
                Instant.now().getEpochSecond() + LIFETIME_SECONDS);
    }

    private static String hex(byte[] secret) {
        StringBuilder key = new StringBuilder(64);
        for (byte value : secret) {
            key.append(Character.forDigit((value & 0xff) >>> 4, 16));
            key.append(Character.forDigit(value & 0x0f, 16));
        }
        return key.toString();
    }

    String encode() {
        return String.join("\n", HEADER, sender, recipient, Long.toString(expires), key, label);
    }

    String fileName(String recipientLabel) {
        String time = DateTimeFormatter.ofPattern("yyMMdd_HHmm", Locale.ROOT).withZone(ZoneId.systemDefault())
                .format(Instant.ofEpochSecond(expires - LIFETIME_SECONDS));
        return "BTDS_" + filePart(label) + "_to_" + filePart(recipientLabel) + "_" + time + ".btds";
    }

    private static String filePart(String label) {
        String clean = Normalizer.normalize(label, Normalizer.Form.NFKC)
                .replaceAll("[^\\p{L}\\p{Nd}]+", "-").replaceAll("^-|-$", "");
        return clean.isEmpty() ? "device" : clean.substring(0, Math.min(40, clean.length())).replaceAll("-$", "");
    }

    static PeerInvite parse(String text) {
        String[] fields = text.replaceAll("[\r\n]+\\z", "").replace("\r\n", "\n").split("\n", -1);
        if (text.length() > MAX_BYTES || fields.length != 6 || !fields[0].equals(HEADER)
                || !fields[3].matches("[0-9]{1,19}")) throw new IllegalArgumentException();
        long expiry = Long.parseLong(fields[3]);
        long now = Instant.now().getEpochSecond();
        if (expiry < now || expiry > now + LIFETIME_SECONDS + 60) throw new IllegalArgumentException();
        return new PeerInvite(fields[1], fields[2], fields[4], fields[5], expiry);
    }

    static String add(String existing, String local, String remote, String key, String label) {
        if (existing.trim().isEmpty()) existing = local;
        else {
            PeerLink.Config config = new PeerLink.Config(existing);
            if (!config.local.equals(local) || config.peers.containsKey(remote)) throw new IllegalArgumentException();
        }
        String result = existing.trim() + "\n" + remote + " " + key + " " + label;
        new PeerLink.Config(result);
        return result;
    }

    String senderConfig(String existing, String recipientLabel) {
        if (!existing.trim().isEmpty()) {
            PeerLink.Config config = new PeerLink.Config(existing);
            byte[] registered = config.peers.get(recipient);
            if (registered != null) {
                if (!config.local.equals(sender) || !hex(registered).equals(key)) throw new IllegalArgumentException();
                return existing;
            }
        }
        return add(existing, sender, recipient, key, recipientLabel);
    }

    Registration registration(String existing) {
        if (existing.trim().isEmpty()) return Registration.NEW;
        PeerLink.Config config = new PeerLink.Config(existing);
        if (!config.local.equals(recipient)) throw new IllegalArgumentException();
        byte[] previous = config.peers.get(sender);
        if (previous == null) return Registration.NEW;
        return hex(previous).equals(key) ? Registration.SAME : Registration.DIFFERENT;
    }

    String receiverConfig(String existing, boolean replace) {
        Registration registration = registration(existing);
        if (registration == Registration.SAME) return existing;
        if (registration == Registration.NEW) return add(existing, recipient, sender, key, label);
        if (!replace) throw new IllegalArgumentException();

        PeerLink.Config config = new PeerLink.Config(existing);
        String[] lines = existing.trim().split("\\R");
        for (int i = 1; i < lines.length; i++) {
            if (lines[i].trim().split("\\s+", 2)[0].equals(sender)) {
                lines[i] = sender + " " + key + " " + config.labels.get(sender);
                break;
            }
        }
        String result = String.join("\n", lines);
        new PeerLink.Config(result);
        return result;
    }
}
