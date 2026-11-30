import socket
import threading
import json
import database

HOST = 'localhost'
PORT = 10000

server_socket = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
server_socket.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
server_socket.bind((HOST, PORT))
server_socket.listen(10)

# Потокобезопасный реестр активных подключений для Push-уведомлений: {user_id: client_socket}
active_connections = {}
connections_lock = threading.Lock()


def send_packet(sock, text: str):
    try:
        sock.sendall((text + '\n').encode('utf-8'))
    except Exception as e:
        print(f"Ошибка отправки пакета: {e}")


def handle_client(client_socket, client_address):
    print(f"Подключился клиент: {client_address}")
    current_user_id = None
    # Используем makefile для надежного построчного чтения пакетов любой длины (включая ключи RSA)
    socket_file = client_socket.makefile('r', encoding='utf-8')

    try:
        while True:
            line = socket_file.readline()
            if not line:
                break

            text = line.strip()
            if not text:
                continue

            # Ограничиваем split(4), чтобы внутри последнего аргумента (JSON/Base64) не резались символы '|'
            parts = text.split('|', 5)
            command = parts[0]
            print(f"[{client_address}] Команда: {command}")

            if command == 'REGISTER':
                if len(parts) < 6:
                    print(f"❌ Неверный формат REGISTER, частей: {len(parts)}")
                    send_packet(client_socket, "REGISTER_ERROR|INVALID_FORMAT")
                    continue

                is_success, user_id = database.register_user(
                    parts[1], parts[2], parts[3], parts[4], parts[5]
                )
                if is_success:
                    current_user_id = user_id
                    with connections_lock:
                        active_connections[current_user_id] = client_socket
                    send_packet(client_socket, f"REGISTER_SUCCESS|{user_id}")
                else:
                    send_packet(client_socket, f"REGISTER_ERROR|{user_id}")

            elif command == 'LOGIN':
                # Формат: LOGIN|login|password
                user_data = database.verify_user(parts[1], parts[2])
                if user_data:
                    current_user_id = user_data['user_id']
                    with connections_lock:
                        active_connections[current_user_id] = client_socket

                    payload = json.dumps(user_data)
                    send_packet(client_socket, f"LOGIN_SUCCESS|{payload}")
                else:
                    send_packet(client_socket, "LOGIN_ERROR|INVALID_CREDENTIALS")

            elif command == 'GET_PUBLIC_KEY':
                # Формат: GET_PUBLIC_KEY|chat_id|requester_id
                partner_info = database.get_chat_partner_key(parts[1], parts[2])
                if partner_info:
                    payload = json.dumps(partner_info)
                    send_packet(client_socket, f"PUBLIC_KEY_SUCCESS|{parts[1]}|{payload}")
                else:
                    send_packet(client_socket, "PUBLIC_KEY_ERROR|NOT_FOUND")

            elif command == 'GET_CHATS':
                chats = database.get_users_chats(parts[1])
                send_packet(client_socket, f"GET_CHATS_SUCCESS|{json.dumps(chats)}")

            elif command == 'GET_MESSAGES':
                messages = database.get_messages(parts[1])
                send_packet(client_socket, f"GET_MESSAGES_SUCCESS|{parts[1]}|{json.dumps(messages)}")

            elif command == 'SEND_MESSAGE':
                # Формат: SEND_MESSAGE|chat_id|sender_id|encrypted_json_envelope
                chat_id = int(parts[1])
                sender_id = int(parts[2])
                encrypted_payload = parts[3]

                saved_msg = database.save_messages(chat_id, sender_id, encrypted_payload)
                if saved_msg:
                    send_packet(client_socket, f"SEND_MESSAGE_SUCCESS|{chat_id}")

                    # Push-уведомление всем участникам чата, которые сейчас онлайн (кроме отправителя)
                    members = database.get_chat_members(chat_id)
                    push_payload = f"NEW_MESSAGE_PUSH|{json.dumps(saved_msg)}"

                    with connections_lock:
                        for member_id in members:
                            if member_id != sender_id and member_id in active_connections:
                                send_packet(active_connections[member_id], push_payload)
                else:
                    send_packet(client_socket, "SEND_MESSAGE_ERROR")

            elif command == 'CREATE_CHAT':
                result = database.create_personal_chat(parts[1], parts[2])
                send_packet(client_socket, f"CREATE_CHAT_RESULT|{result}")

    except ConnectionResetError:
        print(f"⚠️ Соединение разорвано клиентом {client_address}")
    except Exception as e:
        print(f"❌ Ошибка при обработке клиента {client_address}: {e}")
    finally:
        if current_user_id is not None:
            with connections_lock:
                if active_connections.get(current_user_id) == client_socket:
                    del active_connections[current_user_id]
        socket_file.close()
        client_socket.close()
        print(f"🔌 Клиент {client_address} (ID: {current_user_id}) отключился.")


print(f"🚀 Сервер E2EE запущен на {HOST}:{PORT} и ждет подключений...")
while True:
    client_socket, client_address = server_socket.accept()
    client_thread = threading.Thread(target=handle_client, args=(client_socket, client_address), daemon=True)
    client_thread.start()