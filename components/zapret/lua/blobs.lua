-- VortexPass zapret2 payload blobs
-- Loaded after zapret-lib.lua with working directory set to bin/

fake_tls_google = readfile("files/tls_clienthello_www_google_com.bin")
fake_tls_max = readfile("files/tls_clienthello_max_ru.bin")
fake_tls_4pda = readfile("files/tls_clienthello_4pda_to.bin")
fake_quic_google = readfile("files/quic_initial_www_google_com.bin")
fake_discord_udp = readfile("files/ACTIVE_DISCORD_UDP.bin")
fake_game_udp = readfile("files/ACTIVE_GAME_UDP.bin")
fake_stun = readfile("files/stun.bin")
fake_wireguard = readfile("files/wireguard_initiation.bin")
