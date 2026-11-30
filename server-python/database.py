import psycopg2
import hashlib
import secrets

DB_CONFIG = {
    'dbname': 'messenger_db',
    'user': 'postgres',
    'password': '12345',
    'host': 'localhost',
    'port': '5432'
}


def get_connection():
    return psycopg2.connect(**DB_CONFIG)


def hash_password(password: str, salt: str = None) -> str:
    if salt is None:
        salt = secrets.token_hex(16)  # 16 байт (32 hex-символа) криптографической соли
    pwd_hash = hashlib.sha256((salt + password).encode('utf-8')).hexdigest()
    return f"{salt}${pwd_hash}"


def check_password(password: str, stored_value: str) -> bool:
    if '$' not in stored_value:
        return False
    salt, original_hash = stored_value.split('$', 1)
    return hash_password(password, salt) == stored_value


def register_user(login, password, name, public_key, encrypted_private_key):
    conn = get_connection()
    cur = conn.cursor()
    try:
        cur.execute('SELECT id FROM users WHERE login = %s', (login,))
        if cur.fetchone() is not None:
            return False, None

        secured_password = hash_password(password)
        cur.execute(
            '''INSERT INTO users (login, password_hash, display_name, public_key, encrypted_private_key) 
               VALUES (%s, %s, %s, %s, %s) RETURNING id''',
            (login, secured_password, name, public_key, encrypted_private_key)
        )
        new_id = cur.fetchone()[0]
        conn.commit()
        return True, new_id
    except Exception as e:
        conn.rollback()
        print("Ошибка регистрации:", e)
        return False, str(e)
    finally:
        cur.close()
        conn.close()


def verify_user(login, password):
    conn = get_connection()
    cur = conn.cursor()
    try:
        cur.execute(
            'SELECT id, password_hash, public_key, encrypted_private_key FROM users WHERE login = %s',
            (login,)
        )
        row = cur.fetchone()
        if row is not None and check_password(password, row[1]):
            return {
                'user_id': row[0],
                'public_key': row[2],
                'encrypted_private_key': row[3]
            }
        return None
    finally:
        cur.close()
        conn.close()


def get_chat_partner_key(chat_id, requester_id):
    """Возвращает публичный ключ собеседника в личном чате"""
    conn = get_connection()
    cur = conn.cursor()
    try:
        query = """
            SELECT u.id, u.public_key 
            FROM chat_members cm
            JOIN users u ON cm.user_id = u.id
            WHERE cm.chat_id = %s AND cm.user_id != %s
            LIMIT 1
        """
        cur.execute(query, (chat_id, requester_id))
        row = cur.fetchone()
        if row:
            return {'partner_id': row[0], 'public_key': row[1]}
        return None
    finally:
        cur.close()
        conn.close()


def get_chat_members(chat_id):
    """Возвращает список ID всех участников чата для Push-уведомлений"""
    conn = get_connection()
    cur = conn.cursor()
    try:
        cur.execute('SELECT user_id FROM chat_members WHERE chat_id = %s', (chat_id,))
        return [row[0] for row in cur.fetchall()]
    finally:
        cur.close()
        conn.close()


def save_messages(chat_id, sender_id, encrypted_payload):
    conn = get_connection()
    cur = conn.cursor()
    try:
        cur.execute(
            '''INSERT INTO messages (chat_id, sender_id, message_text, sent_at) 
               VALUES (%s, %s, %s, NOW()) RETURNING sent_at''',
            (chat_id, sender_id, encrypted_payload)
        )
        sent_at = cur.fetchone()[0]

        cur.execute('SELECT display_name FROM users WHERE id = %s', (sender_id,))
        sender_name = cur.fetchone()[0]

        conn.commit()
        return {
            'chat_id': int(chat_id),
            'sender_id': int(sender_id),
            'sender_name': sender_name,
            'text': encrypted_payload,
            'time': sent_at.isoformat()
        }
    except Exception as e:
        conn.rollback()
        print("Ошибка сохранения сообщения:", e)
        return None
    finally:
        cur.close()
        conn.close()


def create_personal_chat(current_user_id, target_login):
    conn = get_connection()
    cur = conn.cursor()
    try:
        cur.execute("SELECT id FROM users WHERE login = %s", (target_login,))
        target_user = cur.fetchone()

        if not target_user:
            return "USER_NOT_FOUND"
        target_user_id = target_user[0]

        if int(current_user_id) == target_user_id:
            return "CANNOT_CHAT_WITH_SELF"

        check_query = """
            SELECT c.id 
            FROM chats c
            JOIN chat_members m1 ON c.id = m1.chat_id
            JOIN chat_members m2 ON c.id = m2.chat_id
            WHERE c.is_group = FALSE 
              AND m1.user_id = %s 
              AND m2.user_id = %s
        """
        cur.execute(check_query, (current_user_id, target_user_id))
        existing_chat = cur.fetchone()
        if existing_chat:
            return f"CHAT_ALREADY_EXISTS|{existing_chat[0]}"

        cur.execute("INSERT INTO chats (is_group) VALUES (FALSE) RETURNING id")
        new_chat_id = cur.fetchone()[0]

        cur.execute("INSERT INTO chat_members (chat_id, user_id) VALUES (%s, %s), (%s, %s)",
                    (new_chat_id, current_user_id, new_chat_id, target_user_id))
        conn.commit()

        return f"SUCCESS|{new_chat_id}"

    except Exception as e:
        conn.rollback()
        print("Ошибка при создании чата:", e)
        return "ERROR"
    finally:
        cur.close()
        conn.close()


def get_users_chats(user_id):
    conn = get_connection()
    cur = conn.cursor()
    try:
        formated_chats = []
        cur.execute('''
            SELECT DISTINCT ON (chats.id) 
                chats.id, 
                COALESCE(chats.name, (
                    SELECT u.display_name 
                    FROM chat_members other_member 
                    JOIN users u ON other_member.user_id = u.id 
                    WHERE other_member.chat_id = chats.id AND other_member.user_id != %s 
                    LIMIT 1
                )) as chat_name, 
                chats.is_group, 
                messages.message_text as last_message, 
                messages.sent_at as last_time 
            FROM chats 
            JOIN chat_members ON chats.id = chat_members.chat_id 
            LEFT JOIN messages ON chats.id = messages.chat_id 
            WHERE chat_members.user_id = %s 
            ORDER BY chats.id, messages.sent_at DESC
        ''', (user_id, user_id))
        chats = cur.fetchall()

        for row in chats:
            chat = {
                'chat_id': row[0],
                'name': row[1],
                'is_group': row[2],
                'last_message': row[3] if row[3] else "",
                'sent_at': row[4].strftime("%H:%M") if row[4] else ""
            }
            formated_chats.append(chat)
        return formated_chats
    finally:
        cur.close()
        conn.close()


def get_messages(chat_id):
    conn = get_connection()
    cur = conn.cursor()
    try:
        cur.execute('''
            SELECT messages.sender_id, users.display_name, messages.message_text, messages.sent_at 
            FROM messages 
            JOIN users ON messages.sender_id = users.id 
            WHERE messages.chat_id = %s 
            ORDER BY messages.sent_at ASC
        ''', (chat_id,))
        messages = cur.fetchall()
        formated_messages = []
        for row in messages:
            msg = {
                'sender_id': row[0],
                'sender_name': row[1],
                'text': row[2],
                'time': row[3].isoformat(),
            }
            formated_messages.append(msg)
        return formated_messages
    finally:
        cur.close()
        conn.close()